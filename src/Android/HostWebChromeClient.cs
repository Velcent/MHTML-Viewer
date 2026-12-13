using Android.Views;

/// <summary>Fullscreen video player untuk media.local (padanan perilaku viewer WebView2).</summary>
internal sealed class HostWebChromeClient : Android.Webkit.WebChromeClient {
	readonly WebView shell;

	public HostWebChromeClient(WebView shell) {
		this.shell = shell;
	}

	public override void OnShowCustomView(View? view, Android.Webkit.WebChromeClient.ICustomViewCallback? callback) {
		if (view != null && callback != null) Native.RunOnUi(() => shell.ShowCustomVideo(view, callback));
	}

	public override void OnHideCustomView() => Native.RunOnUi(shell.HideCustomVideo);
}