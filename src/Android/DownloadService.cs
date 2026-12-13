using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;

/// <summary>
/// Foreground service (tipe dataSync) yang hidup selama ada download berjalan.
/// Selama service aktif, proses dikecualikan dari pembatasan background (freezer/doze/standby),
/// sehingga unduhan docs dan APK tetap jalan saat app di background atau layar mati.
/// Progres tampil sebagai notifikasi ongoing. Pola sama dengan UpdateFileProvider:
/// [Register] + deklarasi manual di AndroidManifest.xml, tanpa AndroidX.
/// </summary>
[Register("com.velcent.MHTMLViewer.DownloadService")]
internal sealed class DownloadService : Service {
	const int ProgressId = 0x4457;   // notifikasi progres (ongoing)
	const int ResultId = 0x4458;     // notifikasi hasil (auto-cancel)
	const string ChannelId = "downloads";
	const string ActionPause = "com.velcent.MHTMLViewer.action.PAUSE_DOWNLOAD";
	const long MinPostIntervalMs = 500;

	static DownloadService? instance;
	static Snapshot latest = new("Preparing download...", string.Empty, 0, true, false);
	static string lastKey = string.Empty;
	static long lastPostAt;
	static int smallIconId;

	/// <summary>Diisi shell (WebView): membatalkan download aktif saat aksi Pause di notifikasi ditekan.</summary>
	public static Action? PauseRequested;

	sealed record Snapshot(string Title, string Text, int Percent, bool Indeterminate, bool Idle);

	NotificationManager manager = null!;
	PowerManager.WakeLock? wakeLock;

	public DownloadService() { }
	public DownloadService(IntPtr handle, JniHandleOwnership transfer) : base(handle, transfer) { }

	// ===== API statis untuk kode shared (dipanggil via #if ANDROID) =====

	/// <summary>Idempoten; aman dipanggil berulang selama masih ada job aktif/antre.</summary>
	public static void Begin(Context context) => Native.RunOnUi(() => {
		if (instance != null) return;
		try {
			context.StartForegroundService(new Intent(context, typeof(DownloadService)));
		} catch (Exception ex) {
			// Android 12+ bisa menolak start FGS dari background; download tetap jalan tanpa FGS.
			Android.Util.Log.Warn("MHTMLViewer", "Download foreground service not started: " + ex.Message);
		}
	});

	/// <summary>Hentikan service + hapus notifikasi progres saat tidak ada download lagi.</summary>
	public static void End() => Native.RunOnUi(() => {
		latest = new Snapshot("Preparing download...", string.Empty, 0, true, false);
		lastKey = string.Empty;
		if (instance == null) return;
		instance.StopForeground(StopForegroundFlags.Remove);
		instance.StopSelf();
	});

	/// <summary>Progres download koleksi (DocsDownloader).</summary>
	public static void PublishDocs(string name, DownloadProgress p) {
		bool indeterminate = p.Total <= 0 || p.Status is "maintenance" or "waiting" or "verifying";
		bool idle = p.Status is "maintenance" or "waiting";
		int percent = p.Total > 0 ? (int)Math.Clamp(p.Done * 100 / p.Total, 0, 100) : 0;
		string speed = p.Speed > 0 ? $" - {Fmt(p.Speed)}/s" : string.Empty;
		string text = p.Status switch {
			"downloading" => p.Total > 0 ? $"{percent}% - {Fmt(p.Done)} / {Fmt(p.Total)}{speed}" : Fmt(p.Done) + speed,
			"verifying" => "Verifying checksums...",
			"retrying" => p.Message.Length > 0 ? p.Message : "Retrying...",
			"waiting" => "Waiting for internet...",
			"maintenance" => "Under maintenance - resumes automatically",
			"done" => "Download complete",
			_ => p.Status
		};
		Publish(name, text, percent, indeterminate, idle, name + "|" + p.Status);
	}

	/// <summary>Progres unduh APK update (AppUpdateService).</summary>
	public static void PublishUpdate(string version, double percent, string status) {
		int pct = (int)Math.Clamp(percent * 100, 0, 100);
		string title = version.Length > 0 ? "App update v" + version : "App update";
		Publish(title, pct > 0 ? $"{pct}% - {status}" : status, pct, pct <= 0 && status != "Done", false, title + "|" + status);
	}

	/// <summary>Notifikasi hasil (tanpa progress bar, bisa di-tap/dismiss) saat job sukses.</summary>
	public static void ShowResult(string title, string text) => Native.RunOnUi(() => {
		instance?.manager.Notify(ResultId, instance.Build(new Snapshot(title, text, 0, false, false), ongoing: false));
	});

	static void Publish(string title, string text, int percent, bool indeterminate, bool idle, string key) => Native.RunOnUi(() => {
		latest = new Snapshot(title, text, percent, indeterminate, idle);
		bool force = key != lastKey; // ganti judul/status selalu langsung tampil
		lastKey = key;
		instance?.Post(force);
	});

	static string Fmt(long bytes) {
		string[] unit = { "B", "KB", "MB", "GB", "TB" };
		double value = bytes;
		int i = 0;
		while (value >= 1024 && i < unit.Length - 1) { value /= 1024; i++; }
		return i == 0 ? bytes + " B" : value.ToString("0.#") + " " + unit[i];
	}

	// ===== Lifecycle service =====

	public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId) {
		if (intent?.Action == ActionPause) {
			PauseRequested?.Invoke();
			return StartCommandResult.NotSticky;
		}
		instance = this;
		manager = (NotificationManager)GetSystemService(NotificationService)!;
		var channel = new NotificationChannel(ChannelId, "Downloads", NotificationImportance.Low);
		channel.Description = "Ongoing download progress";
		channel.SetShowBadge(false);
		manager.CreateNotificationChannel(channel);

		var pm = (PowerManager)GetSystemService(PowerService)!;
		wakeLock = pm.NewWakeLock(WakeLockFlags.Partial, "MHTMLViewer:Downloads")!;
		wakeLock.SetReferenceCounted(false);

		StartForeground(ProgressId, Build(latest, ongoing: true), ForegroundService.TypeDataSync);
		lastPostAt = SystemClock.ElapsedRealtime();
		SyncWakeLock();
		// NotSticky: kalau proses dibunuh OS, jangan hidupkan service tanpa job; partial tetap resumable.
		return StartCommandResult.NotSticky;
	}

	void Post(bool force) {
		SyncWakeLock();
		long now = SystemClock.ElapsedRealtime();
		if (now - lastPostAt < (force ? 200 : MinPostIntervalMs)) return;
		lastPostAt = now;
		manager.Notify(ProgressId, Build(latest, ongoing: true));
	}

	/// <summary>CPU tetap jalan saat transfer/verifikasi; dilepas saat idle (maintenance/tunggu internet).</summary>
	void SyncWakeLock() {
		if (wakeLock == null) return;
		if (latest.Idle) { if (wakeLock.IsHeld) wakeLock.Release(); }
		else if (!wakeLock.IsHeld) wakeLock.Acquire();
	}

	Notification Build(Snapshot s, bool ongoing) {
		var pendingFlags = PendingIntentFlags.UpdateCurrent |
			(OperatingSystem.IsAndroidVersionAtLeast(31) ? PendingIntentFlags.Immutable : 0);
		var open = new Intent(this, typeof(MainActivity));
		open.SetFlags(ActivityFlags.SingleTop | ActivityFlags.NewTask);
		var builder = new Notification.Builder(this, ChannelId);
		builder.SetSmallIcon(SmallIcon());
		builder.SetContentTitle(s.Title);
		builder.SetContentText(s.Text);
		builder.SetContentIntent(PendingIntent.GetActivity(this, 0, open, pendingFlags)!);
		builder.SetOngoing(ongoing);
		builder.SetOnlyAlertOnce(true);
		builder.SetAutoCancel(!ongoing);
		builder.SetShowWhen(false);
		if (ongoing) {
			builder.SetProgress(100, s.Percent, s.Indeterminate);
			if (PauseRequested != null) {
				var pause = new Intent(this, typeof(DownloadService));
				pause.SetAction(ActionPause);
				var action = new Notification.Action.Builder(Android.Resource.Drawable.IcMediaPause, "Pause",
					PendingIntent.GetService(this, 1, pause, pendingFlags)!);
				builder.AddAction(action.Build()!);
			}
		}
		return builder.Build()!;
	}

	int SmallIcon() {
		if (smallIconId == 0) {
			smallIconId = Resources!.GetIdentifier("ic_launcher_foreground", "drawable", PackageName);
			if (smallIconId == 0) smallIconId = ApplicationInfo!.Icon;
		}
		return smallIconId;
	}

#pragma warning disable CA1422 // OnTimeout hanya dipanggil OS pada API 34+; di bawahnya tidak pernah dipanggil.
	public override void OnTimeout(int startId) {
		// Android 15+: kuota dataSync 6 jam/24 jam habis. Lepas foreground; download lanjut
		// best-effort di proses yang masih hidup, partial tetap bisa di-resume.
		StopForeground(StopForegroundFlags.Remove);
		StopSelf();
	}
#pragma warning restore CA1422

	public override IBinder? OnBind(Intent? intent) => null;

	public override void OnDestroy() {
		if (wakeLock != null) {
			if (wakeLock.IsHeld) wakeLock.Release();
			wakeLock = null;
		}
		if (ReferenceEquals(instance, this)) instance = null;
		base.OnDestroy();
	}
}