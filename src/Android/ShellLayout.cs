/// <summary>Root FrameLayout; setiap perubahan ukuran meneruskan layout 3 WebView (padanan WM_SIZE).</summary>
internal sealed class ShellLayout : Android.Widget.FrameLayout {
	readonly WebView shell;

	public ShellLayout(WebView shell) : base(Native.Activity) {
		this.shell = shell;
		SetBackgroundColor(Android.Graphics.Color.ParseColor("#101010"));
	}

	protected override void OnLayout(bool changed, int left, int top, int right, int bottom) {
		base.OnLayout(changed, left, top, right, bottom);
		if (changed) shell.OnRootLayout();
	}
}