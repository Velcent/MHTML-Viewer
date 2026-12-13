using Android.App;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;

/// <summary>
/// Padanan lapisan Native Win32 untuk Android: marshaling UI thread, dialog,
/// fullscreen (padanan maximize), minimize, dan installer APK self-update.
/// </summary>
internal static class Native {
	public static Activity Activity = null!;
	static readonly Handler Ui = new(Looper.MainLooper!);
	public static bool IsFullscreen;
	static string? pendingApk;

	public static void RunOnUi(Action action) {
		if (Looper.MyLooper() == Looper.MainLooper) action();
		else Ui.Post(action);
	}

	public static int Dp(int value) => (int)(value * Activity.Resources!.DisplayMetrics!.Density + 0.5f);
	public static int PxToDp(int px) => (int)(px / Activity.Resources!.DisplayMetrics!.Density);

	/// <summary>Tanda tangan sama dengan Native.ShowMessage Win32 agar kode shared tidak berubah.</summary>
	public static void ShowMessage(IntPtr owner, string text, string caption) {
		RunOnUi(() => new AlertDialog.Builder(Activity)
			.SetTitle(caption)!
			.SetMessage(text)!
			.SetPositiveButton("OK", (s, e) => { })!
			.Show());
	}

	public static void ShowToast(string text) =>
		RunOnUi(() => Android.Widget.Toast.MakeText(Activity, text, ToastLength.Long)!.Show());

	public static void Minimize() => Activity.MoveTaskToBack(true);
	public static void CloseApp() => Activity.Finish();

	public static void ToggleFullscreen() => SetFullscreen(!IsFullscreen);

	public static void SetFullscreen(bool fullscreen) {
		IsFullscreen = fullscreen;
		if (OperatingSystem.IsAndroidVersionAtLeast(30)) {
			var controller = Activity.Window!.InsetsController!;
			if (fullscreen) {
				controller.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
				controller.Hide(WindowInsets.Type.SystemBars());
			} else {
				controller.Show(WindowInsets.Type.SystemBars());
			}
		} else {
#pragma warning disable CA1422
			Activity.Window!.DecorView.SystemUiFlags = fullscreen
				? SystemUiFlags.ImmersiveSticky | SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation |
				  SystemUiFlags.LayoutStable | SystemUiFlags.LayoutHideNavigation
				: SystemUiFlags.Visible;
#pragma warning restore CA1422
		}
	}

	public static void InstallApk(string apkPath) {
		pendingApk = apkPath;
		TryInstallPending();
	}

	/// <summary>Dipanggil lagi saat OnResume: user mungkin baru mengizinkan "install unknown apps".</summary>
	public static void TryInstallPending() {
		if (pendingApk == null || !File.Exists(pendingApk)) return;
		if (Build.VERSION.SdkInt >= BuildVersionCodes.O && !Activity.PackageManager!.CanRequestPackageInstalls()) {
			ShowToast("Allow \"Install unknown apps\" for MHTML Viewer, then return to the app.");
			Activity.StartActivity(new Intent(Android.Provider.Settings.ActionManageUnknownAppSources,
				Android.Net.Uri.Parse("package:" + Activity.PackageName)));
			return;
		}
		string path = pendingApk;
		pendingApk = null;
		var uri = UpdateFileProvider.GetUriForFile(new Java.IO.File(path));
		var intent = new Intent(Intent.ActionView);
		intent.SetDataAndType(uri, "application/vnd.android.package-archive");
		intent.SetFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
		Activity.StartActivity(intent);
	}
}