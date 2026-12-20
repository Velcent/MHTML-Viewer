using System.Collections.Concurrent;
using System.Reflection;

/// <summary>
/// Loads HTML, JavaScript, and icon resources embedded into the application assembly.
/// Teks di-cache karena script viewer di-inject ulang setiap navigasi.
/// </summary>
internal static class EmbeddedResourceLoader {
	static readonly Assembly Assembly = typeof(EmbeddedResourceLoader).Assembly;
	static readonly ConcurrentDictionary<string, string> TextCache = new(StringComparer.Ordinal);
	static readonly ConcurrentDictionary<string, string> FullNames = new(StringComparer.Ordinal);

	public static byte[] LoadBytes(string resourceName) {
		using Stream stream = Open(resourceName);
		using var buffer = new MemoryStream();
		stream.CopyTo(buffer);
		return buffer.ToArray();
	}

	public static string LoadText(string resourceName) => TextCache.GetOrAdd(resourceName, static name => {
		using Stream stream = Open(name);
		using var reader = new StreamReader(stream);
		return reader.ReadToEnd();
	});

	static Stream Open(string resourceName) {
		// Resource di-embed dari subfolder; cocokkan suffix agar call site tidak tergantung path.
		string fullName = FullNames.GetOrAdd(resourceName, static name =>
			Assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(name, StringComparison.Ordinal))
			?? throw new InvalidOperationException($"Embedded resource '{name}' was not found."));
		return Assembly.GetManifestResourceStream(fullName)
			?? throw new InvalidOperationException($"Embedded resource '{resourceName}' was not found.");
	}
}