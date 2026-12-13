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
		RequestStorageAccess();
		RequestNotificationAccess();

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

	void RequestStorageAccess() {
		if (OperatingSystem.IsAndroidVersionAtLeast(30)) {
			if (!Android.OS.Environment.IsExternalStorageManager) {
				Native.ShowToast("Grant \"All files access\" so local docs folders can be opened.");
				try {
					StartActivity(new Intent(Android.Provider.Settings.ActionManageAppAllFilesAccessPermission,
						Android.Net.Uri.Parse("package:" + PackageName)));
				} catch (ActivityNotFoundException) {
					// Sebagian OEM tidak punya layar per-app; buka daftar umum.
					StartActivity(new Intent(Android.Provider.Settings.ActionManageAllFilesAccessPermission));
				}
			}
		} else if (CheckSelfPermission(Android.Manifest.Permission.ReadExternalStorage) != Permission.Granted) {
			RequestPermissions(new[] {
				Android.Manifest.Permission.ReadExternalStorage,
				Android.Manifest.Permission.WriteExternalStorage }, 0x51);
		}
	}

	void RequestNotificationAccess() {
		// Android 13+: tanpa izin ini notifikasi progres download tidak tampil di drawer.
		if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
			CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted)
			RequestPermissions(new[] { Android.Manifest.Permission.PostNotifications }, 0x52);
	}

	protected override void OnResume() {
		base.OnResume();
		shell?.ResumeWebViews();
		Native.TryInstallPending();
		if (!storageUpgradeDone && shell != null && shell.ShouldRestartForStorageUpgrade()) {
			storageUpgradeDone = true;
			Recreate(); // OnCreate ulang → ResolveHomeRoot dengan izin sudah true → shared root
		}
	}
	protected override void OnPause() { shell?.PauseWebViews(); State.Save(State.Current); base.OnPause(); }
	protected override void OnDestroy() { shell?.Dispose(); base.OnDestroy(); }

	public override void OnBackPressed() {
		if (shell == null || !shell.HandleBack()) Native.Minimize();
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