using Avalonia;

namespace Kiriha.Services;

public sealed class VideoFrame
{
    public VideoFrame(PixelSize size)
    {
        Size = size;
        Stride = size.Width * 4;
        Pixels = new byte[(long)Stride * size.Height];
    }

    public PixelSize Size { get; }

    public int Stride { get; }

    public byte[] Pixels { get; }
}
