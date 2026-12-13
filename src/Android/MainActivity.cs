using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;

[Activity(
	Label = "MHTML Viewer",
	MainLauncher = true,
	Exported = true,
	Icon = "@mipmap/ic_launcher",
	Theme = "@android:style/Theme.Material.NoActionBar",
	ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.ScreenLayout |
		ConfigChanges.SmallestScreenSize | ConfigChanges.UiMode | ConfigChanges.KeyboardHidden,
	WindowSoftInputMode = SoftInput.AdjustResize)]
internal sealed class MainActivity : Activity {
	WebView? shell;
	bool shellStarted;              // shell baru di-load setelah storage + notification granted
	bool permissionsGranted;        // storage + notification granted → homepage boleh load
	bool storagePromptShown;        // layar grant otomatis hanya sekali (cegah loop Settings)
	bool notificationPromptShown;
	bool permissionRequestInFlight; // dialog sistem RequestPermissions masih tampil
	TaskCompletionSource? homePermissionGate; // di-await shell tepat sebelum load homepage
	AlertDialog? grantDialog;
	static bool storageUpgradeDone; // static: selamat dari Recreate, cegah loop

	protected override void OnCreate(Bundle? savedInstanceState) {
		base.OnCreate(savedInstanceState);
		Native.Activity = this;
		Window!.SetBackgroundDrawable(new Android.Graphics.Drawables.ColorDrawable(Android.Graphics.Color.ParseColor("#1e1e1e")));
		if (!OperatingSystem.IsAndroidVersionAtLeast(35)) {
			// API 35+ edge-to-edge dipaksa; warna bar diatur lewat insets + background, bukan API ini.
			Window.SetStatusBarColor(Android.Graphics.Color.ParseColor("#1e1e1e"));
			Window.SetNavigationBarColor(Android.Graphics.Color.ParseColor("#101010"));
		}

		shell = new WebView();
		// Wrapper diberi padding system bars; ShellLayout tetap menghitung area konten bersih.
		var root = new FrameLayout(this);
		root.SetBackgroundColor(Android.Graphics.Color.ParseColor("#101010"));
		root.AddView(shell.Create(), new FrameLayout.LayoutParams(
			ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
		root.SetOnApplyWindowInsetsListener(new SystemBarsInsetsListener());
		SetContentView(root);
		Native.SetFullscreen(State.Current.Maximized);
		// Shell (title bar) langsung load supaya UI tampil selama user grant izin.
		// Homepage + ResolveHomeRoot baru jalan di InitializeAsync setelah gate izin selesai,
		// jadi folder fallback Android/data/.../files/MHTMLViewer tidak ke-create duluan.
		StartShell();
	}

	// ===== Gate izin: storage dulu → notification → tepat sebelum homepage load =====

	/// <summary>Dipanggil InitializeAsync tepat sebelum load homepage; selesai hanya
	/// setelah storage + notification granted. Flow-nya sendiri digerakkan OnResume.</summary>
	public Task WaitForStartupPermissionsAsync() {
		if (permissionsGranted) return Task.CompletedTask;
		homePermissionGate ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		return homePermissionGate.Task;
	}

	void ContinuePermissionFlow() {
		if (permissionsGranted || permissionRequestInFlight) return;
		if (grantDialog?.IsShowing == true) { grantDialog.Dismiss(); grantDialog = null; }
		if (!HasStorageAccess()) {
			if (!storagePromptShown) { storagePromptShown = true; RequestStorageAccess(); }
			else ShowGrantRequiredDialog("Storage access required",
				"Grant \"All files access\" so MHTML Viewer can open and download docs folders.",
				OpenStorageSettings);
			return;
		}
		if (!HasNotificationAccess()) {
			if (!notificationPromptShown) { notificationPromptShown = true; RequestNotificationAccess(); }
			else ShowGrantRequiredDialog("Notifications required",
				"Allow notifications so download progress stays visible while the app is in the background.",
				OpenNotificationSettings);
			return;
		}
		permissionsGranted = true;
		homePermissionGate?.TrySetResult(); // lanjutan InitializeAsync: ResolveHomeRoot → ShowHomeAsync
	}

	bool HasStorageAccess() {
		if (OperatingSystem.IsAndroidVersionAtLeast(30)) return Android.OS.Environment.IsExternalStorageManager;
		return CheckSelfPermission(Android.Manifest.Permission.ReadExternalStorage) == Permission.Granted;
	}

	bool HasNotificationAccess() =>
		!OperatingSystem.IsAndroidVersionAtLeast(33) ||
		CheckSelfPermission(Android.Manifest.Permission.PostNotifications) == Permission.Granted;

	void RequestStorageAccess() {
		if (OperatingSystem.IsAndroidVersionAtLeast(30)) {
			Native.ShowToast("Grant \"All files access\" so local docs folders can be opened.");
			OpenStorageSettings();
		} else if (!HasStorageAccess()) {
			permissionRequestInFlight = true;
			RequestPermissions(new[] {
				Android.Manifest.Permission.ReadExternalStorage,
				Android.Manifest.Permission.WriteExternalStorage }, 0x51);
		}
	}

	void RequestNotificationAccess() {
		if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
			CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted) {
			permissionRequestInFlight = true;
			RequestPermissions(new[] { Android.Manifest.Permission.PostNotifications }, 0x52);
		}
	}

	public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults) {
		base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
		if (requestCode is not (0x51 or 0x52)) return;
		permissionRequestInFlight = false;
		ContinuePermissionFlow(); // cek ulang izin asli; kalau ditolak → dialog ajakan grant
	}

	void StartShell() {
		if (shellStarted || shell == null) return;
		shellStarted = true;
		_ = shell.InitializeAsync().ContinueWith(t => {
			if (t.Exception == null) return;
			string error = t.Exception.GetBaseException().ToString();
			Native.RunOnUi(() => {
				Directory.CreateDirectory(AppPaths.TempDirectory);
				File.WriteAllText(Path.Combine(AppPaths.TempDirectory, "startup-error.txt"), error);
				Native.ShowMessage(IntPtr.Zero, error, "Startup Error");
			});
		});
	}

	// Izin ditolak terus (dialog sistem sudah tidak muncul lagi): arahkan manual, jangan loop.
	void ShowGrantRequiredDialog(string title, string message, Action openSettings) {
		if (grantDialog?.IsShowing == true) return;
		grantDialog = new AlertDialog.Builder(this)
			.SetTitle(title)!
			.SetMessage(message)!
			.SetCancelable(false)!
			.SetPositiveButton("Open Settings", (s, e) => openSettings())!
			.SetNegativeButton("Exit", (s, e) => Native.CloseApp())!
			.Show();
	}

	void OpenStorageSettings() {
		if (!OperatingSystem.IsAndroidVersionAtLeast(30)) { OpenAppDetailsSettings(); return; }
		try {
			StartActivity(new Intent(Android.Provider.Settings.ActionManageAppAllFilesAccessPermission,
				Android.Net.Uri.Parse("package:" + PackageName)));
		} catch (ActivityNotFoundException) {
			// Sebagian OEM tidak punya layar per-app; buka daftar umum.
			StartActivity(new Intent(Android.Provider.Settings.ActionManageAllFilesAccessPermission));
		}
	}

	void OpenNotificationSettings() {
		try {
			var intent = new Intent(Android.Provider.Settings.ActionAppNotificationSettings);
			intent.PutExtra(Android.Provider.Settings.ExtraAppPackage, PackageName);
			StartActivity(intent);
		} catch (ActivityNotFoundException) { OpenAppDetailsSettings(); }
	}

	void OpenAppDetailsSettings() =>
		StartActivity(new Intent(Android.Provider.Settings.ActionApplicationDetailsSettings,
			Android.Net.Uri.Parse("package:" + PackageName)));

	protected override void OnResume() {
		base.OnResume();
		shell?.ResumeWebViews();
		Native.TryInstallPending();
		ContinuePermissionFlow();
		if (!storageUpgradeDone && shell != null && shell.ShouldRestartForStorageUpgrade()) {
			storageUpgradeDone = true;
			Recreate(); // OnCreate ulang → ResolveHomeRoot dengan izin sudah true → shared root
		}
	}
	protected override void OnPause() {
		shell?.PauseWebViews();
		if (shellStarted) State.Save(State.Current); // jangan tulis state sebelum shell jalan
		base.OnPause();
	}
	protected override void OnDestroy() {
		grantDialog?.Dismiss();
		grantDialog = null;
		shell?.Dispose();
		base.OnDestroy();
	}

	public override void OnBackPressed() {
		// HandleBack false selama homepage belum load (gate izin belum lewat) → minimize.
		if (!shellStarted || shell == null || !shell.HandleBack()) Native.Minimize();
	}

	protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data) {
		base.OnActivityResult(requestCode, resultCode, data);
		if (requestCode == FolderPicker.RequestCode) FolderPicker.OnResult(resultCode, data);
	}
}

/// <summary>Padding root mengikuti system bars (edge-to-edge Android 15+); saat fullscreen insets jadi 0.</summary>
internal sealed class SystemBarsInsetsListener : Java.Lang.Object, View.IOnApplyWindowInsetsListener {
	public WindowInsets OnApplyWindowInsets(View? v, WindowInsets? insets) {
		if (v != null && insets != null) {
			if (OperatingSystem.IsAndroidVersionAtLeast(30)) {
				var bars = insets.GetInsets(WindowInsets.Type.SystemBars());
				v.SetPadding(bars.Left, bars.Top, bars.Right, bars.Bottom);
			} else {
#pragma warning disable CA1422
				v.SetPadding(insets.SystemWindowInsetLeft, insets.SystemWindowInsetTop,
					insets.SystemWindowInsetRight, insets.SystemWindowInsetBottom);
#pragma warning restore CA1422
			}
		}
		return insets!;
	}
}