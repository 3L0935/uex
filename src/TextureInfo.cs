using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse_Conversion;
using SkiaSharp;

namespace Uex;

/// <summary>
/// What a consumer of exported images needs and cannot read back from a PNG: the cooked pixel format, whether the
/// texture is sampled as sRGB, its compression settings (TC_Normalmap, TC_Masks, ...) and its address modes. Without
/// it, a pipeline has to guess colour space from the file name.
/// </summary>
static class TextureInfo
{
    static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".webp", ".tga", ".dds", ".bmp", ".hdr", ".exr" };

    /// <summary>One entry per texture image written by the export session (dependencies of a mesh or material included).</summary>
    public static List<object> Collect(Session s, IReadOnlyList<ExportResult> results)
    {
        var list = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in results.Where(r => r.Success && r.ObjectPath != null && r.DiskFilePaths is { Count: > 0 }))
        {
            var files = r.DiskFilePaths.Where(f => ImageExts.Contains(Path.GetExtension(f)) && seen.Add(f)).ToList();
            if (files.Count == 0) continue;
            UTexture tex;
            try
            {
                if (!s.Provider.TryLoadPackageObject(Session.Norm(r.ObjectPath) + "." + ObjectName(r.ObjectPath), out tex)) continue;
            }
            catch { continue; }
            foreach (var file in files)
            {
                int? w = null, h = null;
                try { using var codec = SKCodec.Create(file); if (codec != null) { w = codec.Info.Width; h = codec.Info.Height; } }
                catch { }
                var pd = tex.PlatformData;
                list.Add(new
                {
                    texture = tex.GetPathName(),
                    name = tex.Name,
                    @class = tex.ExportType,
                    file,
                    width = w,
                    height = h,
                    sourceWidth = pd?.SizeX,
                    sourceHeight = pd?.SizeY,
                    format = tex.Format.ToString(),
                    srgb = tex.SRGB,
                    compression = tex.CompressionSettings.ToString(),
                    lodGroup = tex.LODGroup.ToString(),
                    normalMap = tex.IsNormalMap,
                    hdr = tex.IsHDR,
                    @virtual = pd?.VTData != null,
                    // UDIM-like layout of a virtual texture: UVs span 0..W x 0..H, one block per UV unit (1x1 otherwise)
                    blocks = new[] { pd?.VTData?.WidthInBlocks ?? 1u, pd?.VTData?.HeightInBlocks ?? 1u },
                    addressX = (tex as UTexture2D)?.AddressX.ToString(),
                    addressY = (tex as UTexture2D)?.AddressY.ToString(),
                });
            }
        }
        return list;
    }

    static string ObjectName(string objectPath)
    {
        var p = objectPath.Trim();
        var dot = p.LastIndexOf('.'); var slash = p.LastIndexOf('/');
        return dot > slash ? p[(dot + 1)..].Split(':')[0] : p[(slash + 1)..];
    }
}
