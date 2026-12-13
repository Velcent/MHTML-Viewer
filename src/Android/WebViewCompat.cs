using Android.Views;
using AWebView = Android.Webkit.WebView;

/// <summary>
/// Extension padanan API WebView2 supaya body method port tetap identik dengan Windows.
/// </summary>
internal static class WebViewCompat {
	// Script yang dikirim sebelum page finished (setIcon/setTitle/hideLoading awal)
	// diantre dulu, lalu di-flush urut oleh HostWebViewClient.OnPageFinished.
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AWebView, PendingScripts> pending = new();

	sealed class PendingScripts {
		public bool Ready;
		public readonly List<string> Scripts = new();
	}

	public static Task ExecuteScriptAsync(this AWebView web, string script) {
		Native.RunOnUi(() => {
			var state = pending.GetValue(web, _ => new PendingScripts());
			if (state.Ready) web.EvaluateJavascript(script, null);
			else state.Scripts.Add(script);
		});
		return Task.CompletedTask;
	}

	public static void Navigate(this AWebView web, string url) => Native.RunOnUi(() => {
		MarkLoading(web);
		web.LoadUrl(url);
	});

	public static void NavigateToString(this AWebView web, string html) => Native.RunOnUi(() => {
		MarkLoading(web);
		web.LoadDataWithBaseURL("https://app.local/", WebMessageBridge.InjectShim(html), "text/html", "utf-8", null);
	});

	static void MarkLoading(AWebView web) {
		var state = pending.GetValue(web, _ => new PendingScripts());
		state.Ready = false;
		state.Scripts.Clear(); // script halaman lama tidak relevan lagi
	}

	public static void FlushScripts(AWebView web) {
		var state = pending.GetValue(web, _ => new PendingScripts());
		state.Ready = true;
		foreach (string script in state.Scripts) web.EvaluateJavascript(script, null);
		state.Scripts.Clear();
	}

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