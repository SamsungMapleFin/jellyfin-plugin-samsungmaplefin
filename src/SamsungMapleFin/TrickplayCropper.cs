using System;
using System.Collections.Generic;
using SkiaSharp;

namespace SamsungMapleFin;

/// <summary>
/// Cuts one thumbnail out of a Jellyfin trickplay sheet (e.g. 10x10 tiles of 320x146 = 3200x1460 JPEG),
/// which is far too big for a 2010 TV to decode. Keeps the last decoded sheets and recent thumbs.
/// </summary>
public static class TrickplayCropper
{
    private const int MaxSheets = 2;
    private const int MaxThumbs = 300;
    private static readonly object Gate = new();
    private static readonly LinkedList<KeyValuePair<string, SKBitmap>> Sheets = new();
    private static readonly Dictionary<string, byte[]> Thumbs = new();
    private static readonly Queue<string> ThumbOrder = new();

    public static byte[]? CachedThumb(string key)
    {
        lock (Gate)
        {
            return Thumbs.TryGetValue(key, out var b) ? b : null;
        }
    }

    public static SKBitmap? CachedSheet(string key)
    {
        lock (Gate)
        {
            for (var n = Sheets.First; n is not null; n = n.Next)
            {
                if (n.Value.Key == key)
                {
                    return n.Value.Value;
                }
            }

            return null;
        }
    }

    public static SKBitmap? AddSheet(string key, byte[] jpeg)
    {
        var bmp = SKBitmap.Decode(jpeg);
        if (bmp is null)
        {
            return null;
        }

        lock (Gate)
        {
            Sheets.AddFirst(new KeyValuePair<string, SKBitmap>(key, bmp));
            while (Sheets.Count > MaxSheets)
            {
                var last = Sheets.Last!;
                Sheets.RemoveLast();
                last.Value.Value.Dispose();
            }
        }

        return bmp;
    }

    /// <summary>Crop tile (col,row) of size w x h and encode as JPEG.</summary>
    public static byte[]? Crop(SKBitmap sheet, int col, int row, int w, int h, string key)
    {
        var rect = new SKRectI(col * w, row * h, (col * w) + w, (row * h) + h);
        if (rect.Right > sheet.Width || rect.Bottom > sheet.Height || w <= 0 || h <= 0)
        {
            return null;
        }

        byte[] bytes;
        lock (Gate)
        {
            using var sub = new SKBitmap(w, h);
            if (!sheet.ExtractSubset(sub, rect))
            {
                return null;
            }

            using var img = SKImage.FromBitmap(sub);
            using var data = img.Encode(SKEncodedImageFormat.Jpeg, 80);
            bytes = data.ToArray();
            Thumbs[key] = bytes;
            ThumbOrder.Enqueue(key);
            while (ThumbOrder.Count > MaxThumbs)
            {
                Thumbs.Remove(ThumbOrder.Dequeue());
            }
        }

        return bytes;
    }
}
