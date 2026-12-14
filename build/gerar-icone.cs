#:property ManagePackageVersionsCentrally=false
#:property PublishAot=false
#:package SkiaSharp@3.119.4
// Uso: dotnet run build/gerar-icone.cs -- <pasta de saída>
// Gera o ícone do FileBrowser: SVG (fonte), PNGs e .ico multi-tamanho, a partir das mesmas formas.
using System.Globalization;
using System.Text;
using SkiaSharp;

var outDir = args.Length > 0 ? args[0] : ".";
Directory.CreateDirectory(outDir);
var inv = CultureInfo.InvariantCulture;

// ---- Formas, numa grade de 256 x 256 ----
// Fundo: quadrado arredondado azul (nuvem). Pasta âmbar na frente, com uma nuvem branca.
const float TileX = 16, TileY = 16, TileSize = 224, TileR = 52;
const string FolderBack = "M52,96 A16,16 0 0 1 68,80 H110 A10,10 0 0 1 117,83 L130,96 H188 A16,16 0 0 1 204,112 V180 H52 Z";
const float FrontX = 40, FrontY = 116, FrontW = 176, FrontH = 88, FrontR = 16;
// Nuvem: base arredondada + dois círculos (união; todos brancos).
var cloudCircles = new (float cx, float cy, float r)[] { (110, 158, 17), (136, 151, 24) };
const float CloudX = 90, CloudY = 152, CloudW = 76, CloudH = 30, CloudR = 15;

var tileTop = SKColor.Parse("#3B8BF6"); var tileBottom = SKColor.Parse("#1D4FD8");
var backColor = SKColor.Parse("#E8960C");
var frontTop = SKColor.Parse("#FFD45C"); var frontBottom = SKColor.Parse("#F7AE1A");
var shadow = new SKColor(0x0B, 0x2A, 0x7A, 0x55);

// ---- SVG ----
string F(float v) => v.ToString("0.##", inv);
var svg = new StringBuilder();
svg.AppendLine("""<svg xmlns="http://www.w3.org/2000/svg" width="256" height="256" viewBox="0 0 256 256">""");
svg.AppendLine("  <title>FileBrowser</title>");
svg.AppendLine("  <defs>");
svg.AppendLine(inv, $"""    <linearGradient id="tile" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#3B8BF6"/><stop offset="1" stop-color="#1D4FD8"/></linearGradient>""");
svg.AppendLine(inv, $"""    <linearGradient id="front" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#FFD45C"/><stop offset="1" stop-color="#F7AE1A"/></linearGradient>""");
svg.AppendLine("  </defs>");
svg.AppendLine(inv, $"""  <rect x="{F(TileX)}" y="{F(TileY)}" width="{F(TileSize)}" height="{F(TileSize)}" rx="{F(TileR)}" fill="url(#tile)"/>""");
svg.AppendLine(inv, $"""  <path d="{FolderBack}" fill="#E8960C"/>""");
svg.AppendLine(inv, $"""  <rect x="{F(FrontX)}" y="{F(FrontY + 6)}" width="{F(FrontW)}" height="{F(FrontH)}" rx="{F(FrontR)}" fill="#0B2A7A" fill-opacity="0.33"/>""");
svg.AppendLine(inv, $"""  <rect x="{F(FrontX)}" y="{F(FrontY)}" width="{F(FrontW)}" height="{F(FrontH)}" rx="{F(FrontR)}" fill="url(#front)"/>""");
svg.AppendLine("""  <g fill="#FFFFFF">""");
svg.AppendLine(inv, $"""    <rect x="{F(CloudX)}" y="{F(CloudY)}" width="{F(CloudW)}" height="{F(CloudH)}" rx="{F(CloudR)}"/>""");
foreach (var (cx, cy, r) in cloudCircles)
    svg.AppendLine(inv, $"""    <circle cx="{F(cx)}" cy="{F(cy)}" r="{F(r)}"/>""");
svg.AppendLine("  </g>");
svg.AppendLine("</svg>");
File.WriteAllText(Path.Combine(outDir, "filebrowser.svg"), svg.ToString(), new UTF8Encoding(false));

// ---- Rasterização ----
SKBitmap Render(int size)
{
    var bmp = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Unpremul));
    using var canvas = new SKCanvas(bmp);
    canvas.Clear(SKColors.Transparent);
    canvas.Scale(size / 256f);
    using var p = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };

    p.Shader = SKShader.CreateLinearGradient(new SKPoint(0, TileY), new SKPoint(0, TileY + TileSize), [tileTop, tileBottom], SKShaderTileMode.Clamp);
    canvas.DrawRoundRect(TileX, TileY, TileSize, TileSize, TileR, TileR, p);
    p.Shader = null;

    p.Color = backColor;
    using (var back = SKPath.ParseSvgPathData(FolderBack)) canvas.DrawPath(back, p);

    p.Color = shadow;
    canvas.DrawRoundRect(FrontX, FrontY + 6, FrontW, FrontH, FrontR, FrontR, p);

    p.Color = SKColors.White; // a opacidade da cor multiplica o gradiente
    p.Shader = SKShader.CreateLinearGradient(new SKPoint(0, FrontY),new SKPoint(0, FrontY + FrontH), [frontTop, frontBottom], SKShaderTileMode.Clamp);
    canvas.DrawRoundRect(FrontX, FrontY, FrontW, FrontH, FrontR, FrontR, p);
    p.Shader = null;

    p.Color = SKColors.White;
    canvas.DrawRoundRect(CloudX, CloudY, CloudW, CloudH, CloudR, CloudR, p);
    foreach (var (cx, cy, r) in cloudCircles) canvas.DrawCircle(cx, cy, r, p);
    canvas.Flush();
    return bmp;
}

byte[] Png(SKBitmap bmp)
{
    using var img = SKImage.FromBitmap(bmp);
    using var data = img.Encode(SKEncodedImageFormat.Png, 100);
    return data.ToArray();
}

// Entrada DIB clássica (32 bpp + máscara AND) para os tamanhos pequenos; PNG para 256.
byte[] Dib(SKBitmap bmp)
{
    int s = bmp.Width;
    using var ms = new MemoryStream();
    using var w = new BinaryWriter(ms);
    w.Write(40); w.Write(s); w.Write(s * 2); w.Write((short)1); w.Write((short)32);
    w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
    for (int y = s - 1; y >= 0; y--)
        for (int x = 0; x < s; x++)
        {
            var c = bmp.GetPixel(x, y);
            w.Write(c.Blue); w.Write(c.Green); w.Write(c.Red); w.Write(c.Alpha);
        }
    int maskStride = ((s + 31) / 32) * 4;
    for (int y = s - 1; y >= 0; y--)
    {
        var row = new byte[maskStride];
        for (int x = 0; x < s; x++)
            if (bmp.GetPixel(x, y).Alpha == 0) row[x / 8] |= (byte)(0x80 >> (x % 8));
        w.Write(row);
    }
    return ms.ToArray();
}

int[] icoSizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
var entries = new List<(int size, byte[] data)>();
foreach (var size in icoSizes)
{
    using var bmp = Render(size);
    entries.Add((size, size >= 256 ? Png(bmp) : Dib(bmp)));
}
using (var fs = File.Create(Path.Combine(outDir, "filebrowser.ico")))
using (var w = new BinaryWriter(fs))
{
    w.Write((short)0); w.Write((short)1); w.Write((short)entries.Count);
    int offset = 6 + 16 * entries.Count;
    foreach (var (size, data) in entries)
    {
        w.Write((byte)(size >= 256 ? 0 : size)); w.Write((byte)(size >= 256 ? 0 : size));
        w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
        w.Write(data.Length); w.Write(offset);
        offset += data.Length;
    }
    foreach (var (_, data) in entries) w.Write(data);
}

foreach (var size in new[] { 16, 32, 48, 256, 512 })
{
    using var bmp = Render(size);
    File.WriteAllBytes(Path.Combine(outDir, $"filebrowser-{size}.png"), Png(bmp));
}
Console.WriteLine($"Gerado em {Path.GetFullPath(outDir)}");
