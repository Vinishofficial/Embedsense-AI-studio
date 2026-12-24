using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Models;
using SkiaSharp;
using Svg.Skia;

namespace ElectroFlow.App.Rendering;

/// <summary>
/// Loads and caches all component SVG vector pictures and library thumbnail bitmaps once at startup.
/// </summary>
public sealed class ComponentVisualRegistry : IDisposable
{
    public static ComponentVisualRegistry Shared { get; } = new();

    private readonly ConcurrentDictionary<string, SKSvg?> _svgs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Bitmap?> _thumbnails = new(StringComparer.OrdinalIgnoreCase);
    // An older schematic can embed different art under an existing library ID.
    private readonly ConditionalWeakTable<string, SKSvg> _embedded = new();
    private readonly ConditionalWeakTable<string, Bitmap> _embeddedThumbnails = new();
    private readonly string _assetsDir;

    private ComponentVisualRegistry()
    {
        _assetsDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Components");
        PreloadAll();
    }

    public string AssetsDirectory => _assetsDir;

    public void PreloadAll()
    {
        foreach (var template in ComponentCatalog.GetAllIncludingCustom())
        {
            GetPicture(template.TypeId);
            GetThumbnail(template.TypeId);
        }
    }

    public void RefreshCustomVisual(string typeId)
    {
        if (_svgs.TryRemove(typeId, out var oldSvg))
            oldSvg?.Dispose();
        if (_thumbnails.TryRemove(typeId, out var oldBmp))
            oldBmp?.Dispose();

        GetPicture(typeId);
        GetThumbnail(typeId);
    }

    public void PrepareEmbedded(ElectronicComponent part)
    {
        string markup = part.GetString(ComponentPropertyKeys.CustomSvgMarkup);
        if (markup.Length == 0) return;
        _embedded.GetValue(markup, static source =>
        {
            var svg = new SKSvg();
            try
            {
                if (svg.FromSvg(source) != null) return svg;
            }
            catch (Exception) { /* Fall back to the catalog for malformed embedded art. */ }
            svg.Dispose();
            return null!;
        });
    }

    public SKPicture? GetPicture(ElectronicComponent part)
    {
        string markup = part.GetString(ComponentPropertyKeys.CustomSvgMarkup);
        return markup.Length > 0 && _embedded.TryGetValue(markup, out var svg) && svg?.Picture is { } picture
            ? picture : GetPicture(part.TypeId);
    }

    public Bitmap? GetThumbnail(ElectronicComponent part)
    {
        if (Application.Current is null) return null;
        string markup = part.GetString(ComponentPropertyKeys.CustomSvgMarkup);
        if (markup.Length == 0) return GetThumbnail(part.TypeId);
        PrepareEmbedded(part);
        if (_embeddedThumbnails.TryGetValue(markup, out var cached)) return cached;
        if (!_embedded.TryGetValue(markup, out var svg) || svg?.Picture is not { } picture)
            return GetThumbnail(part.TypeId);
        var thumbnail = RasterizePicture(picture, 64, 44);
        if (thumbnail != null) _embeddedThumbnails.AddOrUpdate(markup, thumbnail);
        return thumbnail;
    }

    public SKPicture? GetPicture(string typeId)
    {
        return _svgs.GetOrAdd(typeId, LoadSvg)?.Picture;
    }

    public Bitmap? GetThumbnail(string typeId)
    {
        if (Application.Current is null)
            return null;
        return _thumbnails.GetOrAdd(typeId, RenderThumbnailBitmap);
    }

    private SKSvg? LoadSvg(string typeId)
    {
        SKSvg? svg = null;
        try
        {
            string path = Path.Combine(_assetsDir, $"{typeId}.svg");
            if (File.Exists(path))
            {
                // Keep SKSvg alive in _svgs because SKSvg owns and disposes its SKPicture.
                svg = new SKSvg();
                if (svg.Load(path) is null || svg.Picture is null)
                {
                    svg.Dispose();
                    return null;
                }
                return svg;
            }

            string? markup = ComponentCatalog.Get(typeId)?.CustomSvgMarkup;
            if (!string.IsNullOrWhiteSpace(markup))
            {
                svg = new SKSvg();
                if (svg.FromSvg(markup) is null || svg.Picture is null)
                {
                    svg.Dispose();
                    return null;
                }
                return svg;
            }

            return null;
        }
        catch
        {
            svg?.Dispose();
            return null;
        }
    }

    public static Bitmap? RenderPreviewBitmapFromMarkup(string svgMarkup, int width = 220, int height = 140)
    {
        if (string.IsNullOrWhiteSpace(svgMarkup)) return null;
        try
        {
            using var svg = new SKSvg();
            var picture = svg.FromSvg(svgMarkup);
            if (picture is null) return null;
            return RasterizePicture(picture, width, height);
        }
        catch
        {
            return null;
        }
    }

    private Bitmap? RenderThumbnailBitmap(string typeId)
    {
        var picture = GetPicture(typeId);
        return picture is null ? null : RasterizePicture(picture, 64, 44);
    }

    private static Bitmap? RasterizePicture(SKPicture picture, int targetW, int targetH)
    {
        var rect = picture.CullRect;
        if (rect.Width <= 0 || rect.Height <= 0) return null;

        using var bitmap = new SKBitmap(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);

        float scale = Math.Min((targetW - 8f) / rect.Width, (targetH - 8f) / rect.Height);
        float dx = (targetW - rect.Width * scale) * 0.5f - rect.Left * scale;
        float dy = (targetH - rect.Height * scale) * 0.5f - rect.Top * scale;
        canvas.Translate(dx, dy);
        canvas.Scale(scale);
        canvas.DrawPicture(picture);
        canvas.Flush();

        return new Bitmap(
            PixelFormat.Bgra8888,
            AlphaFormat.Premul,
            bitmap.GetPixels(),
            new PixelSize(targetW, targetH),
            new Vector(96, 96),
            bitmap.RowBytes);
    }

    public void Dispose()
    {
        foreach (var svg in _svgs.Values)
            svg?.Dispose();
        _svgs.Clear();
        foreach (var source in _embedded) source.Value?.Dispose();
        _embedded.Clear();
        foreach (var thumbnail in _embeddedThumbnails) thumbnail.Value?.Dispose();
        _embeddedThumbnails.Clear();
        foreach (var bmp in _thumbnails.Values)
            bmp?.Dispose();
        _thumbnails.Clear();
    }
}
