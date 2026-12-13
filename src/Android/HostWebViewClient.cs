using AWebView = Android.Webkit.WebView;
using WebResourceResponse = Android.Webkit.WebResourceResponse;
using IWebResourceRequest = Android.Webkit.IWebResourceRequest;

/// <summary>Padanan NavigationStarting/FrameNavigationStarting/WebResourceRequested/NavigationCompleted.</summary>
internal sealed class HostWebViewClient : Android.Webkit.WebViewClient {
	readonly WebView shell;
	readonly string role;

	public HostWebViewClient(WebView shell, string role) {
		this.shell = shell;
		this.role = role;
	}

	public override bool ShouldOverrideUrlLoading(AWebView? view, IWebResourceRequest? request) {
		if (role != "viewer" || request?.Url == null) return false;
		return shell.ShouldOverrideUrl(request.Url.ToString()!, request.IsForMainFrame);
	}

	// Dipanggil di background thread; tidak boleh menyentuh View.
	public override WebResourceResponse? ShouldInterceptRequest(AWebView? view, IWebResourceRequest? request) {
		if (role != "viewer") return null;
		return shell.InterceptRequest(request);
	}

	public override void OnPageFinished(AWebView? view, string? url) {
		string finished = url ?? "";
		Native.RunOnUi(() => {
			if (view != null) WebViewCompat.FlushScripts(view);
			shell.OnPageFinished(role, finished);
		});
	}
}