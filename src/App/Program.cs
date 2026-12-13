using System.Collections.Concurrent;

/// <summary>
/// Application entry point. Windows: Win32/WebView2 shell. Android: MainActivity (folder src/Android).
/// Target lain: console fallback.
/// </summary>
internal static class Program {
#if !ANDROID
	[STAThread]
	private static void Main() {
#if WINDOWS
		using var app = new WebView();
		app.Create();
		SynchronizationContext.SetSynchronizationContext(new SyncContext(app.Handle));
		_ = app.InitializeAsync().ContinueWith(t => {
			if (t.Exception != null) {
				string error = t.Exception.GetBaseException().ToString();
				Directory.CreateDirectory(AppPaths.TempDirectory);
				File.WriteAllText(Path.Combine(AppPaths.TempDirectory, "startup-error.txt"), error);
				Native.ShowMessage(app.Handle, error, "Startup Error");
			}
		}, TaskScheduler.FromCurrentSynchronizationContext());
		Native.RunMessageLoop();
#else
		Console.Error.WriteLine("MHTMLViewer currently uses the WebView2/Win32 backend, which is only available on Windows.");
		Console.Error.WriteLine("Build succeeded for this platform, but the viewer UI is not implemented here yet.");
#endif
	}
#endif
}

#if WINDOWS
/// <summary>
/// Minimal SynchronizationContext that marshals async continuations back through the Win32 message queue.
/// </summary>
internal sealed class SyncContext : SynchronizationContext {
	static readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> Queue = new();
	readonly IntPtr hwnd;

	public SyncContext(IntPtr hwnd) {
		this.hwnd = hwnd;
	}

	public override void Post(SendOrPostCallback d, object? state) {
		Queue.Enqueue((d, state));
		Native.PostMessage(hwnd, Native.WM_CUSTOM, UIntPtr.Zero, IntPtr.Zero);
	}

	public static void DispatchQueuedCallbacks() {
		while (Queue.TryDequeue(out var work)) {
			work.Callback(work.State);
		}
	}
}
#endif