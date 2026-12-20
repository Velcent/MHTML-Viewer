using Java.Interop;

/// <summary>
/// Jembatan chrome.webview.postMessage → C#. Shim (src/Web/Scripts/WebView2Shim.js)
/// disuntik host saat load; file src/Web tetap asli, sama seperti rewrite cid: di Windows.
/// </summary>
internal sealed class WebMessageBridge : Java.Lang.Object {
	const string ShimRes = "WebView2Shim.js";

	readonly WebView shell;
	readonly string source;

	public WebMessageBridge(WebView shell, string source) {
		this.shell = shell;
		this.source = source;
	}

	// Dipanggil dari thread JavaBridge; selalu di-marshal ke UI thread.
	// [Export] WAJIB di .NET Android: tanpa ini JCW tidak membuat method Java-nya,
	// sehingga MhtmlHost.postMessage undefined di JS dan semua pesan UI gagal diam-diam.
	[Android.Webkit.JavascriptInterface]
	[Export("postMessage")]
	public void postMessage(string json) => Native.RunOnUi(() => shell.OnWebMessage(source, json));

	// Sisip <head> satu sumber dengan pipeline MHTML (tidak ada lagi dua implementasi).
	public static string InjectShim(string html) =>
		MhtmlDocumentLoader.InjectHeadScript(html, EmbeddedResourceLoader.LoadText(ShimRes));

	public static byte[] InjectShimBytes(byte[] html) =>
		System.Text.Encoding.UTF8.GetBytes(InjectShim(System.Text.Encoding.UTF8.GetString(html)));
}