using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MFAAvalonia.Services;

// Expand one packed BGR row directly into the locked BGRA framebuffer.
// The final few pixels, including tiny images, never read beyond the source row.
internal static class LiveViewPixels
{
    internal static void Expand(ReadOnlySpan<byte> source, Span<byte> destination, bool allowVector = true)
    {
        if (source.Length % 3 != 0 || source.Length / 3 > destination.Length / 4)
            throw new ArgumentException("实时画面行宽无效。");
        int i = 0, j = 0;
        if (allowVector && Ssse3.IsSupported)
        {
            var shuffle = Vector128.Create((byte)0, 1, 2, 128, 3, 4, 5, 128, 6, 7, 8, 128, 9, 10, 11, 128);
            var alpha = Vector128.Create(0xff000000u).AsByte();
            for (; i <= source.Length - 16; i += 12, j += 16)
            {
                var bgr = MemoryMarshal.Read<Vector128<byte>>(source[i..]);
                var pixels = Ssse3.Shuffle(bgr, shuffle) | alpha;
                MemoryMarshal.Write(destination[j..], in pixels);
            }
        }
        for (; i < source.Length; i += 3, j += 4)
        {
            destination[j] = source[i];
            destination[j + 1] = source[i + 1];
            destination[j + 2] = source[i + 2];
            destination[j + 3] = 255;
        }
    }
}
