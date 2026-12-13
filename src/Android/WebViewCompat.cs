using Android.Views;
using AWebView = Android.Webkit.WebView;

/// <summary>
/// Extension padanan API WebView2 supaya body method port tetap identik dengan Windows.
/// </summary>
internal static class WebViewCompat {
	public static Task ExecuteScriptAsync(this AWebView web, string script) {
		Native.RunOnUi(() => web.EvaluateJavascript(script, null));
		return Task.CompletedTask;
	}

	public static void Navigate(this AWebView web, string url) => Native.RunOnUi(() => web.LoadUrl(url));

	public static void NavigateToString(this AWebView web, string html) =>
		Native.RunOnUi(() => web.LoadDataWithBaseURL("https://app.local/", WebMessageBridge.InjectShim(html), "text/html", "utf-8", null));

	public static (string Mime, string? Encoding) SplitContentType(string contentType) {
		int semi = contentType.IndexOf(';');
		if (semi < 0) return (contentType.Trim(), null);
		string mime = contentType[..semi].Trim();
		int cs = contentType.IndexOf("charset=", StringComparison.OrdinalIgnoreCase);
		string? enc = cs >= 0 ? contentType[(cs + 8)..].Trim() : null;
		return (mime, enc);
	}

	internal sealed class ConsumeLongClick : Java.Lang.Object, View.IOnLongClickListener {
		public bool OnLongClick(View? v) => true;
	}
}