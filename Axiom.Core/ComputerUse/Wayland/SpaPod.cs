using System.Buffers.Binary;

namespace Axiom.Core.ComputerUse.Wayland;

/// <summary>
/// PipeWire's parameter format ("SPA POD"), only as far as a video stream needs it. The C library builds these with
/// inline functions that cannot be called from here: each value is a size, a type and the body, padded to 8 bytes.
/// Numbers from spa/utils/type.h, spa/param/param.h, spa/param/format.h and spa/param/video/raw.h.
/// </summary>
internal static class SpaPod
{
    private const uint Id = 3, Int = 4, Rectangle = 10, Fraction = 11, Object = 15, Choice = 19;
    private const uint ChoiceRange = 1, ChoiceEnum = 3, ChoiceFlags = 4;
    private const uint ObjectFormat = 0x40003, ObjectParamBuffers = 0x40004;
    public const uint ParamEnumFormat = 3, ParamFormat = 4, ParamBuffers = 5;
    private const uint MediaType = 1, MediaSubtype = 2, VideoFormat = 0x20001, VideoSize = 0x20003, VideoFramerate = 0x20004;
    private const uint Video = 2, Raw = 1, BuffersDataType = 6;
    public const uint RgbX = 7, BgrX = 8, RgbA = 11, BgrA = 12;

    private static byte[] Words(params uint[] words)
    {
        var bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        return bytes;
    }

    private static byte[] Pod(uint type, byte[] body)
    {
        var bytes = new byte[8 + (body.Length + 7 & ~7)];
        Words((uint)body.Length, type).CopyTo(bytes, 0);
        body.CopyTo(bytes, 8);
        return bytes;
    }

    // A choice holds the size and type of one value, then the values packed.
    private static byte[] Chosen(uint choice, uint type, int size, params uint[] values)
        => Pod(Choice, [.. Words(choice, 0, (uint)size, type), .. Words(values)]);

    private static byte[] Property(uint key, byte[] value) => [.. Words(key, 0), .. value];

    private static byte[] ObjectOf(uint objectType, uint id, params byte[][] properties)
        => Pod(Object, [.. Words(objectType, id), .. properties.SelectMany(p => p)]);

    /// <summary>The pictures that can be read: four bytes a pixel, any size, at most 15 a second.</summary>
    public static byte[] VideoOffer() => ObjectOf(ObjectFormat, ParamEnumFormat,
        Property(MediaType, Pod(Id, Words(Video))),
        Property(MediaSubtype, Pod(Id, Words(Raw))),
        Property(VideoFormat, Chosen(ChoiceEnum, Id, 4, BgrX, BgrX, BgrA, RgbX, RgbA)),
        Property(VideoSize, Chosen(ChoiceRange, Rectangle, 8, 1920, 1080, 1, 1, 16384, 16384)),
        Property(VideoFramerate, Chosen(ChoiceRange, Fraction, 8, 15, 1, 0, 1, 15, 1)));

    /// <summary>Only memory that can be read (MemPtr and MemFd), no graphics-card buffers.</summary>
    public static byte[] MemoryBuffers() => ObjectOf(ObjectParamBuffers, ParamBuffers,
        Property(BuffersDataType, Chosen(ChoiceFlags, Int, 4, 1 << 1 | 1 << 2)));

    /// <summary>Format and size out of the parameter the stream settled on; null when it is something else.</summary>
    public static (uint Format, int Width, int Height)? ReadFormat(ReadOnlySpan<byte> pod)
    {
        static uint U(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);

        if (pod.Length < 16 || U(pod, 4) != Object || U(pod, 8) != ObjectFormat || U(pod, 0) > pod.Length - 8)
            return null;
        ReadOnlySpan<byte> body = pod.Slice(8, (int)U(pod, 0));
        uint format = 0;
        int width = 0, height = 0;
        for (int at = 8; at + 16 <= body.Length;)
        {
            uint key = U(body, at), size = U(body, at + 8), type = U(body, at + 12);
            if (size > body.Length - at - 16)
                return null;
            ReadOnlySpan<byte> value = body.Slice(at + 16, (int)size);
            // A fixed value may still be wrapped in a choice: its first value is the one.
            if (type == Choice && size >= 16)
            {
                type = U(value, 12);
                value = value[16..];
            }
            if (key == VideoFormat && type == Id && value.Length >= 4)
                format = U(value, 0);
            else if (key == VideoSize && type == Rectangle && value.Length >= 8)
                (width, height) = ((int)U(value, 0), (int)U(value, 4));
            at += 16 + ((int)size + 7 & ~7);
        }
        return format != 0 && width is > 0 and <= 16384 && height is > 0 and <= 16384 ? (format, width, height) : null;
    }

    /// <summary>One frame as <see cref="Picture"/> wants it: blue, green, red, then a filled fourth byte.</summary>
    public static bool CopyFrame(uint format, ReadOnlySpan<byte> source, int stride, int width, int height, Span<byte> target)
    {
        int row = width * 4;
        if (format is not (RgbX or BgrX or RgbA or BgrA) || stride < row || source.Length < (long)stride * (height - 1) + row || target.Length < (long)row * height)
            return false;
        for (int y = 0; y < height; y++)
        {
            Span<byte> line = target.Slice(y * row, row);
            source.Slice(y * stride, row).CopyTo(line);
            for (int i = 0; i < row; i += 4)
            {
                if (format is RgbX or RgbA)
                    (line[i], line[i + 2]) = (line[i + 2], line[i]);
                line[i + 3] = 255;
            }
        }
        return true;
    }
}
