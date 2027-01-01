using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using GE_IMG_Tool;
using GE_IMG_Tool.Lpgs;
using LPGS.Abstractions;

namespace LPGS.Quality;

internal static class Program
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private const string Help = """
        LPGS.Quality 1.4
        fit IMAGE DIRECTORY [--kernel aa|hard|cone] [--shapes 1500] [--max-dim 960] [--seed 20261020]
            [--alpha auto|on|off] [--edge-aware auto|on|off] [--matte continuous|cutout]
            [--alpha-threshold 128] [--strategy detail|classic] [--refine normal|off|high]
            [--candidates 64] [--regions regions.json] [--repair 0.25] [--reserve 20] [--lpips MODEL.lpgsw]
        score REFERENCE RENDER [--roi X,Y,W,H] [--out DIRECTORY] [--weights weights.json] [--lpips MODEL.lpgsw]
        review CASES.json OUTPUT.html
        calibrate VOTES.json DIRECTORY
        """;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length == 0 || args[0] is "help" or "-h" or "--help")
        {
            Console.WriteLine(Help);
            return 0;
        }
        try
        {
            if (args.Length < 3) throw new ArgumentException(Help);
            var options = new Options(args.Skip(3).ToArray());
            switch (args[0])
            {
                case "score": Score(args[1],args[2],options); break;
                case "fit": Fit(args[1],args[2],options); break;
                case "review": options.Validate(); Review.Build(args[1],args[2]); break;
                case "calibrate": options.Validate(); Preferences.Train(args[1],args[2]); break;
                default: throw new ArgumentException(Help);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    internal static T Load<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json)
        ?? throw new InvalidDataException("Empty JSON file: " + path);

    internal static void Save(string path, object value) =>
        File.WriteAllText(path, JsonSerializer.Serialize(value, Json), new UTF8Encoding(false));

    private static void Score(string reference, string render, Options options)
    {
        string? folder = options.Take("out");
        Rectangle? box = options.Take("roi") is { } roi ? ParseBox(roi) : null;
        var weights = options.Take("weights") is { } profile ? Load<QualityWeights>(profile) : null;
        var model = options.Take("lpips") is { } path ? AlexDistance.Load(path) : null;
        options.Validate();
        using var target = new Bitmap(reference);
        using var output = new Bitmap(render);
        if (box is { } b && !new Rectangle(Point.Empty,target.Size).Contains(b))
            throw new ArgumentOutOfRangeException(nameof(roi));
        var size = box?.Size ?? target.Size;
        using var heat = folder == null ? null : new Bitmap(size.Width,size.Height);
        var score = PerceptualQuality.Compare(target,output,box,heat);
        var result = new { region = box, visual = score, personal = weights?.Evaluate(score),
            neural = model?.Compare(target, output, box) };
        Console.WriteLine(JsonSerializer.Serialize(result,Json));
        if (folder == null) return;
        Directory.CreateDirectory(folder);
        heat!.Save(Path.Combine(folder,"perceptual_diff.png"),ImageFormat.Png);
        Save(Path.Combine(folder,"metrics.json"),result);
    }

    internal static Rectangle ParseBox(string data)
    {
        var xywh = data.Split(',').Select(x=>int.Parse(x,CultureInfo.InvariantCulture)).ToArray();
        if (xywh.Length != 4 || xywh[0] < 0 || xywh[1] < 0 || xywh[2] < 1 || xywh[3] < 1 ||
            (long)xywh[0] + xywh[2] > int.MaxValue || (long)xywh[1] + xywh[3] > int.MaxValue)
            throw new ArgumentException("ROI must be x,y,width,height in pixels.");
        return new Rectangle(xywh[0],xywh[1],xywh[2],xywh[3]);
    }

    private static void Fit(string path, string output, Options opts)
    {
        using var source = new Bitmap(path);
        var pixels = Read(source);
        bool translucent = false;
        for (int i=3; i<pixels.Length; i+=4)
            if (pixels[i]<255) { translucent = true; break; }
        bool alpha = opts.Auto("alpha",translucent);
        string strategy = opts.Pick("strategy","detail","classic");
        string kernel = opts.Take("kernel") ?? (strategy == "classic" ? "hard" : "aa");
        if (kernel is not ("hard" or "aa" or "cone") || strategy == "classic" && kernel == "aa")
            throw new ArgumentException("Supported kernels are hard and cone, plus aa in detail mode.");
        var regions = opts.Take("regions") is { } file ? Load<List<RegionSpecDto>>(file) : null;
        var settings = new FitSettingsDto
        {
            KernelId = kernel, MaxShapes = opts.Integer("shapes",1500,1,int.MaxValue),
            Seed = opts.Integer("seed",20261020,int.MinValue,int.MaxValue),
            MaxDim = opts.Integer("max-dim",960,0,4096), Candidates = opts.Integer("candidates",64,1,4096),
            PreserveTransparency = alpha, EdgeAwareMode = opts.Auto("edge-aware",alpha),
            BgColorIndex = alpha ? 2 : 0, UseAlternateBg = alpha,
            AlphaThreshold = opts.Integer("alpha-threshold",128,0,255),
            ReserveRatio = opts.Integer("reserve",20,0,100),
            Extra = new Dictionary<string,string>
            {
                ["strategy"] = strategy,
                ["refine"] = opts.Pick("refine","normal","off","high"),
                ["matte"] = opts.Pick("matte","continuous","cutout")
            },
            Regions = regions, RepairShare = opts.Number("repair",regions == null ? 0 : .25,0,.6)
        };
        var model = opts.Take("lpips") is { } weightPath ? AlexDistance.Load(weightPath) : null;
        opts.Validate();
        Directory.CreateDirectory(output);
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelled = (_,e) => { e.Cancel=true; cancel.Cancel(); };
        Console.CancelKeyPress += cancelled;
        var core = new LpgsCore();
        var request = new FitRequest(pixels,source.Width,source.Height,source.Width*4,settings);
        FitResult result;
        try { result = core.Fit(request,new ProgressLog(),cancel.Token); }
        finally { Console.CancelKeyPress -= cancelled; }

        using var engine = new FittingEngine { Settings = new FittingSettings
        {
            MaxDim = settings.MaxDim, KernelId = settings.KernelId, PreserveTransparency = alpha,
            EdgeAwareMode = settings.EdgeAwareMode, AlphaThreshold = settings.AlphaThreshold,
            UseAlternateBg = alpha, BgColorIndex = settings.BgColorIndex, Extra = settings.Extra.ToDictionary()
        }};
        engine.LoadImage(source);
        var shapes = result.Shapes.Select(s => new ShapeData
        {
            X=s.X, Y=s.Y, Radius=s.Rx, Rx=s.Rx, Ry=s.Ry, Type=s.Kind,
            Angle=s.Angle, R=s.R, G=s.G, B=s.B, A=s.Alpha
        }).ToList();
        var reference = engine.TargetImage!;
        using var native = engine.RenderShapes(shapes)!;
        using var export = FittingEngine.RenderExportPreview(reference.Size,shapes);
        using var heat = new Bitmap(reference.Width,reference.Height);
        var visual = PerceptualQuality.Compare(reference,export,heatmap:heat);
        var diagnostics = new
        {
            version = core.Version, settings, stats = result.Stats, width = reference.Width, height = reference.Height,
            padding = engine.EdgePadding, native = PerceptualQuality.Compare(reference,native), export = visual,
            neural = model?.Compare(reference, export)
        };
        reference.Save(Path.Combine(output,"target.png"),ImageFormat.Png);
        native.Save(Path.Combine(output,"native.png"),ImageFormat.Png);
        export.Save(Path.Combine(output,"preview.png"),ImageFormat.Png);
        heat.Save(Path.Combine(output,"perceptual_diff.png"),ImageFormat.Png);
        Save(Path.Combine(output,"metrics.json"),diagnostics);
        Save(Path.Combine(output,"shapes.json"),result.Shapes);
        Console.WriteLine(JsonSerializer.Serialize(diagnostics,Json));
        if (cancel.IsCancellationRequested) throw new OperationCanceledException("Partial fit saved.");
    }

    private static byte[] Read(Bitmap image)
    {
        var bytes = new byte[checked(image.Width*image.Height*4)];
        var data = image.LockBits(new Rectangle(Point.Empty,image.Size),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
        try
        {
            for (int y=0; y<image.Height; y++)
                Marshal.Copy(data.Scan0 + data.Stride*y,bytes,y*image.Width*4,image.Width*4);
            return bytes;
        }
        finally { image.UnlockBits(data); }
    }

    private sealed class ProgressLog : IProgress<FitProgress>
    {
        private long _last;
        public void Report(FitProgress p)
        {
            if (p.ElapsedMs-_last<3000 && p.ShapeCount!=p.TargetShapes) return;
            _last=p.ElapsedMs;
            Console.Error.WriteLine($"{p.ShapeCount}/{p.TargetShapes}   RMSE {p.Rmse:F3}   {p.ElapsedMs/1000.0:F1} s");
        }
    }

    private sealed class Options
    {
        private readonly Dictionary<string,string> _values = new();
        public Options(string[] args)
        {
            if (args.Length%2!=0) throw new ArgumentException("Supply --option value pairs.");
            for (int i=0;i<args.Length;i+=2)
                if (!args[i].StartsWith("--") || !_values.TryAdd(args[i][2..],args[i+1]))
                    throw new ArgumentException("Unexpected or duplicate option: " + args[i]);
        }
        public string? Take(string key) => _values.Remove(key,out var value) ? value : null;
        public void Validate()
        {
            if (_values.Count>0) throw new ArgumentException("Unknown option: --" + _values.Keys.First());
        }
        public string Pick(string key, params string[] choices)
        {
            var choice = Take(key) ?? choices[0];
            if (choices.Contains(choice)) return choice;
            throw new ArgumentException($"--{key} accepts {string.Join(", ",choices)}.");
        }
        public bool Auto(string key, bool fallback) => Pick(key,"auto","on","off") switch
        {
            "on" => true, "off" => false, _ => fallback
        };
        public int Integer(string key,int fallback,int min,int max)
        {
            if (Take(key) is not { } value) return fallback;
            if (int.TryParse(value,out int n) && n>=min && n<=max) return n;
            throw new ArgumentException($"--{key} must be in [{min},{max}].");
        }
        public double Number(string key,double fallback,double min,double max)
        {
            if (Take(key) is not { } value) return fallback;
            if (double.TryParse(value,out double n) && n>=min && n<=max) return n;
            throw new ArgumentException($"--{key} must be in [{min},{max}].");
        }
    }
}
