/// <summary>
/// Read-only window over a seekable stream. Used to answer HTTP byte-range requests
/// (video/audio seeking) for files served through the WebView2 resource handler.
/// </summary>
internal sealed class PartialReadStream : Stream {
	readonly Stream inner;
	readonly long start;
	long position;

	public PartialReadStream(Stream inner, long start, long length) {
		this.inner = inner;
		this.start = start;
		Length = length;
		inner.Position = start;
	}

	public override bool CanRead => true;
	public override bool CanSeek => true;
	public override bool CanWrite => false;
	public override long Length { get; }

	public override long Position {
		get => position;
		set => Seek(value, SeekOrigin.Begin);
	}

	public override int Read(byte[] buffer, int offset, int count) {
		long remaining = Length - position;
		if (remaining <= 0) return 0;

		int toRead = (int)Math.Min(count, remaining);
		inner.Position = start + position;
		int read = inner.Read(buffer, offset, toRead);
		position += read;
		return read;
	}

	public override long Seek(long offset, SeekOrigin origin) {
		long target = origin switch {
			SeekOrigin.Begin => offset,
			SeekOrigin.Current => position + offset,
			SeekOrigin.End => Length + offset,
			_ => throw new ArgumentOutOfRangeException(nameof(origin))
		};
		position = Math.Clamp(target, 0, Length);
		return position;
	}

	public override void Flush() { }
	public override void SetLength(long value) => throw new NotSupportedException();
	public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

	protected override void Dispose(bool disposing) {
		if (disposing) inner.Dispose();
		base.Dispose(disposing);
	}
}