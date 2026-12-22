using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Svg;
using Windows.Foundation;

// Flattens each weather icon (its underlay, then the artwork on top) into the single PNG the app
// ships. The source SVGs hold thousands of clipped paths and are too slow to parse at run time.
// They live here because WinUI copies every SVG in Assets into the app.
// Usage: dotnet run --project tools/ArtworkRenderer -- tools/ArtworkRenderer src/ForecastCenter/Assets/weather/rendered

// The largest icon is 150 px wide, so this stays sharp up to 200% display scaling. The SVGs'
// thin strips blend differently at other sizes: drawing much larger makes the colors stronger.
const int size = 300;

if (args.Length != 2) throw new ArgumentException("Pass the folder holding artwork and underlays, then the output folder.");
var root = args[0];
var output = Directory.CreateDirectory(args[1]).FullName;
using var device = new CanvasDevice();

foreach (var artwork in Directory.GetFiles(Path.Combine(root, "artwork"), "*.svg"))
{
    var name = Path.GetFileName(artwork);
    using var target = new CanvasRenderTarget(device, size, size, 96);
    using (var drawing = target.CreateDrawingSession())
    {
        drawing.Clear(default(Windows.UI.Color));
        foreach (var layer in new[] { Path.Combine(root, "underlays", name), artwork })
        {
            var xml = File.ReadAllText(layer).Replace("width=\"1000pt\" height=\"1000pt\"", $"width=\"{size}\" height=\"{size}\"");
            using var svg = CanvasSvgDocument.LoadFromXml(device, xml);
            drawing.DrawSvg(svg, new Size(size, size));
        }
    }
    await target.SaveAsync(Path.Combine(output, Path.ChangeExtension(name, ".png")), CanvasBitmapFileFormat.Png);
}
