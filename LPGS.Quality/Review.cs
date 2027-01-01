using System.Drawing.Imaging;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GE_IMG_Tool.Lpgs;

namespace LPGS.Quality;

internal static class Review
{
    internal sealed record Pair(string Group, string Title, string Reference, string A, string B,
        string LabelA, string LabelB, string? Roi = null);

    public static void Build(string manifest, string output)
    {
        var pairs = Program.Load<List<Pair>>(manifest);
        if (pairs.Count == 0) throw new ArgumentException("Empty pair list.");
        var dir = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        var payload = new List<object>();
        foreach (var pair in pairs)
        {
            using var source = new Bitmap(Path.Combine(dir,pair.Reference));
            var rect = pair.Roi == null ? new Rectangle(Point.Empty,source.Size) : Program.ParseBox(pair.Roi);
            if (!new Rectangle(Point.Empty,source.Size).Contains(rect))
                throw new ArgumentException($"ROI outside {pair.Title}.");
            object Candidate(string name,string label)
            {
                using var image = new Bitmap(Path.Combine(dir,name));
                var report = PerceptualQuality.Compare(source,image,rect);
                return new { label, report, png = Encode(image, rect) };
            }
            payload.Add(new
            {
                pair.Group, pair.Title, reference = Encode(source,rect), rect.Width, rect.Height,
                a = Candidate(pair.A,pair.LabelA), b = Candidate(pair.B,pair.LabelB)
            });
        }
        using var template = Assembly.GetExecutingAssembly().GetManifestResourceStream("Review.html")!;
        using var reader = new StreamReader(template);
        // The default HTML-safe JSON encoder prevents labels from closing the data tag.
        var data = JsonSerializer.Serialize(new { metric = PerceptualQuality.Version, cases = payload },Program.Json);
        var html = reader.ReadToEnd().Replace("__REVIEW_JSON__",data);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output,html,new UTF8Encoding(false));
        Console.WriteLine($"Wrote {pairs.Count} local comparisons to {output}.");
    }

    private static string Encode(Bitmap image, Rectangle crop)
    {
        using var piece = image.Clone(crop,PixelFormat.Format32bppArgb);
        using var stream = new MemoryStream();
        piece.Save(stream,ImageFormat.Png);
        return "data:image/png;base64," + Convert.ToBase64String(stream.ToArray());
    }
}
