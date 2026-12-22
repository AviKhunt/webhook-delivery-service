using System.Buffers.Binary;
using System.Buffers.Text;

namespace Hookline.Infrastructure.Services;

/// <summary>A position in the delivery history, exchanged with clients as an opaque string.</summary>
public sealed record PageCursor(DateTimeOffset CreatedAt, Guid Id)
{
    private const int GuidBytes = 16;
    private const int EncodedBytes = sizeof(long) + GuidBytes;

    public string Encode()
    {
        Span<byte> buffer = stackalloc byte[EncodedBytes];
        BinaryPrimitives.WriteInt64BigEndian(buffer, CreatedAt.UtcTicks);
        Id.TryWriteBytes(buffer[sizeof(long)..], bigEndian: true, out _);
        return Base64Url.EncodeToString(buffer);
    }

    public static PageCursor? TryDecode(string text)
    {
        Span<byte> buffer = stackalloc byte[EncodedBytes + 1];
        if (text.Length > EncodedBytes * 2
            || !Base64Url.IsValid(text)
            || !Base64Url.TryDecodeFromChars(text, buffer, out var written)
            || written != EncodedBytes)
        {
            return null;
        }

        var ticks = BinaryPrimitives.ReadInt64BigEndian(buffer);
        return ticks < DateTimeOffset.MinValue.Ticks || ticks > DateTimeOffset.MaxValue.Ticks
            ? null
            : new PageCursor(new DateTimeOffset(ticks, TimeSpan.Zero), new Guid(buffer.Slice(sizeof(long), GuidBytes), bigEndian: true));
    }
}
