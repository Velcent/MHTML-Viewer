using Java.Interop;

/// <summary>
/// Jembatan chrome.webview.postMessage → C#. Shim disuntik host saat load
/// (file src/Web tetap asli, sama seperti rewrite cid: di Windows).
/// </summary>
internal sealed class WebMessageBridge : Java.Lang.Object {
	public const string Shim =
		"(function(){if(window.chrome&&window.chrome.webview&&window.chrome.webview.__mhtml)return;" +
		"var c=window.chrome||{};c.webview={__mhtml:true," +
		"postMessage:function(m){try{MhtmlHost.postMessage(typeof m==='string'?m:JSON.stringify(m));}catch(e){console.error('MhtmlHost.postMessage failed:',e);}}," +
		"addEventListener:function(){},removeEventListener:function(){}};window.chrome=c;})();";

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

	public static string InjectShim(string html) {
		int insert = 0;
		int head = html.IndexOf("<head", StringComparison.OrdinalIgnoreCase);
		if (head >= 0) insert = html.IndexOf('>', head) + 1;
		else {
			int doctype = html.IndexOf("<!doctype", StringComparison.OrdinalIgnoreCase);
			if (doctype >= 0) insert = html.IndexOf('>', doctype) + 1;
		}
		if (insert <= 0) insert = 0;
		return html.Insert(insert, "<script>" + Shim + "</script>");
	}

	public static byte[] InjectShimBytes(byte[] html) =>
		System.Text.Encoding.UTF8.GetBytes(InjectShim(System.Text.Encoding.UTF8.GetString(html)));
}