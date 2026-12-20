/// <summary>Pemetaan ekstensi file → MIME type; dipakai shell Windows/Android dan resource resolver.</summary>
internal static class MimeTypes {
	public static string FromFileName(string fileName) {
		string ext = Path.GetExtension(fileName).ToLowerInvariant();
		return ext switch {
			".html" or ".htm" => "text/html; charset=utf-8",
			".mhtml" or ".mht" => "multipart/related",
			".css" => "text/css; charset=utf-8",
			".js" => "text/javascript; charset=utf-8",
			".xml" => "text/xml; charset=utf-8",
			".json" => "application/json",
			".txt" or ".tsv" => "text/plain; charset=utf-8",
			".mp4" => "video/mp4",
			".webm" => "video/webm",
			".mp3" => "audio/mpeg",
			".wav" => "audio/wav",
			".png" => "image/png",
			".jpg" or ".jpeg" => "image/jpeg",
			".gif" => "image/gif",
			".bmp" => "image/bmp",
			".svg" => "image/svg+xml",
			".ico" => "image/x-icon",
			".webp" => "image/webp",
			".woff" => "font/woff",
			".woff2" => "font/woff2",
			".ttf" => "font/ttf",
			".pdf" => "application/pdf",
			_ => "application/octet-stream"
		};
	}
}