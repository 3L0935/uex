using System.Reflection;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse_Conversion;
using CUE4Parse_Conversion.Textures;
using SkiaSharp;

namespace Uex;

/// <summary>
/// Multi-block virtual textures (UDIM-like VTs, WidthInBlocks x HeightInBlocks &gt; 1, e.g. a 4096x12288 atlas of 1x3
/// blocks). CUE4Parse's DecodeVT (1.2.2.202611) fills the first block only and the other blocks come out as noise.
/// Here every tile is fetched by its virtual address (Morton code of the tile x/y, as UE does), decoded with
/// CUE4Parse's block decoder, its border cropped, and the image written over the exporter's output.
/// </summary>
static class VirtualTextures
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    // Not public in CUE4Parse: resolved once, never throwing (a CUE4Parse update that renames or overloads them only
    // disables the assembly, with a warning, instead of failing exports).
    static readonly MethodInfo ReadInto = Find(typeof(CUE4Parse.UE4.Assets.Objects.FByteBulkData), "ReadBulkDataInto", 1);
    static readonly MethodInfo DecodeBytes = Find(typeof(TextureDecoder), "DecodeBytes", 8);

    static MethodInfo Find(Type t, string name, int parameters)
    {
        try { return t.GetMethods(Any).FirstOrDefault(m => m.Name == name && m.GetParameters().Length == parameters); }
        catch { return null; }
    }

    static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".webp", ".tga", ".dds", ".bmp", ".hdr", ".exr" };

    public static bool IsMultiBlock(UTexture2D t) => t.PlatformData?.VTData is { } vt && vt.WidthInBlocks * vt.HeightInBlocks > 1;

    /// <summary>
    /// Re-decode the multi-block VTs among the export results and overwrite their image files.
    /// Returns one entry per rewritten texture (for the command's JSON); problems go to warnings.
    /// </summary>
    public static List<object> FixExports(Session s, IReadOnlyList<ExportResult> results, List<string> warnings)
    {
        // find them (cheap, serial), then decode and encode them in parallel (the expensive part)
        var todo = new List<(UTexture2D tex, string file, SKEncodedImageFormat fmt)>();
        foreach (var r in results.Where(r => r.Success && r.ObjectPath != null && r.DiskFilePaths is { Count: > 0 }))
        {
            if (!r.DiskFilePaths.Any(f => ImageExts.Contains(Path.GetExtension(f)))) continue;
            UTexture2D tex;
            try
            {
                if (!s.Provider.TryLoadPackageObject(Session.Norm(r.ObjectPath) + "." + ObjectName(r.ObjectPath), out tex) || !IsMultiBlock(tex)) continue;
            }
            catch { continue; }
            foreach (var file in r.DiskFilePaths.Where(f => ImageExts.Contains(Path.GetExtension(f))))
            {
                var fmt = Path.GetExtension(file).ToLowerInvariant() switch
                {
                    ".png" => SKEncodedImageFormat.Png,
                    ".jpg" or ".jpeg" => SKEncodedImageFormat.Jpeg,
                    ".webp" => SKEncodedImageFormat.Webp,
                    _ => (SKEncodedImageFormat?)null,
                };
                if (fmt == null)
                    warnings.Add($"{tex.Name}: multi-block virtual texture exported as {Path.GetExtension(file)}: only block 0 is valid (use --texture-format Png to get every block)");
                else
                    todo.Add((tex, file, fmt.Value));
            }
        }

        var done = new (object item, List<string> warn)[todo.Count];
        Parallel.For(0, todo.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, i =>
        {
            var (tex, file, fmt) = todo[i];
            var warn = new List<string>();
            try
            {
                using var bm = Assemble(tex, out var mip, out var missing);
                using var data = bm.Encode(fmt, 100);
                File.WriteAllBytes(file, data.ToArray());
                var vt = tex.PlatformData.VTData;
                if (mip > 0) warn.Add($"{tex.Name}: virtual texture mip 0 is not cooked for every block; exported mip {mip} ({bm.Width}x{bm.Height})");
                if (missing > 0) warn.Add($"{tex.Name}: {missing} virtual texture tile(s) without data, left transparent");
                done[i] = (new { texture = tex.GetPathName(), file, blocks = new[] { vt.WidthInBlocks, vt.HeightInBlocks }, mip, width = bm.Width, height = bm.Height }, warn);
            }
            catch (Exception e)
            {
                warn.Add($"{tex.Name}: multi-block virtual texture could not be assembled ({Output.Unwrap(e)}); the file has block 0 only");
                done[i] = (null, warn);
            }
        });
        foreach (var (_, warn) in done) warnings.AddRange(warn);   // in input order, deterministic output
        return done.Where(d => d.item != null).Select(d => d.item).ToList();
    }

    static string ObjectName(string objectPath)
    {
        var p = objectPath.Trim();
        var dot = p.LastIndexOf('.'); var slash = p.LastIndexOf('/');
        return dot > slash ? p[(dot + 1)..].Split(':')[0] : p[(slash + 1)..];
    }

    static uint Morton2(uint x)
    {
        x &= 0x0000ffff; x = (x ^ (x << 8)) & 0x00ff00ff; x = (x ^ (x << 4)) & 0x0f0f0f0f;
        x = (x ^ (x << 2)) & 0x33333333; x = (x ^ (x << 1)) & 0x55555555; return x;
    }

    /// <summary>
    /// Some games cook a multi-block VT with mip 0 for the first block only (the other blocks' tiles have no offset and
    /// the game shows them from mip 1): the first mip whose every tile has data.
    /// </summary>
    static int FullMip(FVirtualTextureBuiltData vt)
    {
        int ts = (int)vt.TileSize;
        for (int m = 0; m < vt.NumMips; m++)
        {
            int w = Math.Max(1, (int)vt.Width >> m), h = Math.Max(1, (int)vt.Height >> m), wT = (w + ts - 1) / ts, hT = (h + ts - 1) / ts;
            var to = vt.GetTileOffsetData(m); bool ok = true;
            for (int y = 0; y < hT && ok; y++)
                for (int x = 0; x < wT && ok; x++)
                    ok = to.GetTileOffset(Morton2((uint)x) | (Morton2((uint)y) << 1)) != uint.MaxValue;
            if (ok) return m;
        }
        return 0;
    }

    public static SKBitmap Assemble(UTexture2D tx, out int mip, out int missing, int layer = 0)
    {
        if (ReadInto == null || DecodeBytes == null)
            throw new InvalidOperationException("this CUE4Parse build lacks FByteBulkData.ReadBulkDataInto / TextureDecoder.DecodeBytes");
        var vt = tx.PlatformData.VTData;
        mip = FullMip(vt);
        int ts = (int)vt.TileSize, b = (int)vt.TileBorderSize, phys = ts + 2 * b;
        int W = Math.Max(1, (int)vt.Width >> mip), H = Math.Max(1, (int)vt.Height >> mip);
        int wT = (W + ts - 1) / ts, hT = (H + ts - 1) / ts;
        var info = PixelFormatUtils.PixelFormats[vt.LayerTypes[layer]];
        int tileBytes = info.Get2DImageSizeInBytes(phys, phys);
        var chunks = new Dictionary<int, byte[]>();
        var outPx = new byte[W * H * 4];
        missing = 0;
        for (int ty = 0; ty < hT; ty++)
            for (int tx2 = 0; tx2 < wT; tx2++)
            {
                uint addr = Morton2((uint)tx2) | (Morton2((uint)ty) << 1);
                if (!vt.IsValidAddress(mip, addr)) { missing++; continue; }
                var (ci, off, _) = vt.GetTileData(mip, addr, (uint)layer);
                if (!chunks.TryGetValue(ci, out var cd))
                {
                    var arg = new object[] { null };
                    ReadInto.Invoke(vt.Chunks[ci].BulkData, arg);
                    chunks[ci] = cd = (byte[])arg[0];
                }
                var raw = new byte[tileBytes];
                Buffer.BlockCopy(cd, (int)off, raw, 0, Math.Max(0, Math.Min(tileBytes, cd.Length - (int)off)));
                var da = new object[] { raw, phys, phys, 1, info, tx.IsNormalMap, null, null };
                DecodeBytes.Invoke(null, da);
                var px = (byte[])da[6]; var pf = da[7].ToString();
                int bpp = px.Length / (phys * phys);
                if (bpp is not (1 or 2 or 4)) throw new NotSupportedException($"decoded pixel format {pf} ({bpp} bytes/pixel)");
                bool bgra = pf.StartsWith("PF_B8G8R8A8");
                for (int y = 0; y < ts; y++)
                {
                    int oy = ty * ts + y; if (oy >= H) break;
                    for (int x = 0; x < ts; x++)
                    {
                        int ox = tx2 * ts + x; if (ox >= W) break;
                        int si = ((y + b) * phys + (x + b)) * bpp, di = (oy * W + ox) * 4;
                        if (bpp == 4)
                        {
                            outPx[di] = px[si + (bgra ? 2 : 0)]; outPx[di + 1] = px[si + 1]; outPx[di + 2] = px[si + (bgra ? 0 : 2)]; outPx[di + 3] = px[si + 3];
                        }
                        else
                        {   // 1-2 channel formats: grey, or R/G with B = 0
                            outPx[di] = px[si]; outPx[di + 1] = bpp > 1 ? px[si + 1] : px[si]; outPx[di + 2] = bpp > 1 ? (byte)0 : px[si]; outPx[di + 3] = 255;
                        }
                    }
                }
            }
        var bm = new SKBitmap(W, H, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        System.Runtime.InteropServices.Marshal.Copy(outPx, 0, bm.GetPixels(), outPx.Length);
        return bm;
    }
}
