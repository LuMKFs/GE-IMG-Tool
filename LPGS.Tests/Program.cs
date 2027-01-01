using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using GE_IMG_Tool;
using GE_IMG_Tool.Lpgs;
using LPGS.Abstractions;

int passed = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    Console.WriteLine("PASS  " + message);
    passed++;
}

void Throws<T>(Action action, string message) where T : Exception
{
    try { action(); }
    catch (T) { Check(true, message); return; }
    throw new InvalidOperationException(message);
}

static FitResult Fit(FitRequest req) => new LpgsCore().Fit(req, null, default);
static byte[] Read(Bitmap image)
{
    var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
    try
    {
        var pixels = new byte[image.Width * image.Height * 4];
        for (int y = 0; y < image.Height; y++)
            Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * image.Width * 4, image.Width * 4);
        return pixels;
    }
    finally { image.UnlockBits(data); }
}

static ShapeData Map(ShapeSpec s) => new()
{
    Type = s.Kind, X = s.X, Y = s.Y, Rx = s.Kind == "circle" ? 0 : s.Rx, Ry = s.Kind == "circle" ? 0 : s.Ry,
    Radius = s.Kind == "circle" ? s.Rx : 0, Angle = s.Angle,
    R = s.R, G = s.G, B = s.B, A = s.Alpha
};

static Bitmap Solid(int w, int h, Color color)
{
    var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
    using var g = Graphics.FromImage(bmp);
    g.Clear(color);
    return bmp;
}

// Equal SSD, radically different structure. Removing a single 64-pixel stroke at
// contrast 128 costs as much SSD as shifting all 4096 pixels by 16 levels.
using var line = Solid(64, 64, Color.FromArgb(192,192,192));
using var missing = (Bitmap)line.Clone();
using var tint = Solid(64, 64, Color.FromArgb(208,208,208));
for (int y = 0; y < 64; y++)
{
    line.SetPixel(25, y, Color.FromArgb(64,64,64));
    tint.SetPixel(25, y, Color.FromArgb(80,80,80));
}
using var heat = new Bitmap(64,64);
var lost = PerceptualQuality.Compare(line, missing, heatmap: heat);
var shifted = PerceptualQuality.Compare(line, tint);
Console.WriteLine($"Equal-RMSE control: missing line {lost.Score:F2}, flat shift {shifted.Score:F2}.");
Check(lost.BlackRmse == 16 && shifted.BlackRmse == 16, "equal-RMSE control");
Check(Math.Abs(QualityWeights.Default.Evaluate(lost) - lost.Score) <= .0011, "personal default matches the reference score");
Check(new QualityWeights(0, 3, 0, 0).Evaluate(lost) == lost.Contours, "normalized single-component profile");
Throws<ArgumentException>(() => new QualityWeights(1,-.5,0,0).Evaluate(lost), "reject negative preference");
Throws<ArgumentException>(() => new QualityWeights(0,0,0,0).Evaluate(lost), "reject empty preference");
var ballot = new QualityBallot(PerceptualQuality.Version,
    [new("page", "a", lost, shifted), new("page", "b", shifted, lost), new("same","tie",shifted,shifted)]);
var oneSource = QualityPreferences.Train(ballot);
Check(oneSource is { Votes: 2, Ties: 1, Groups: 1, LeaveOneGroupOutAgreement: null }, "no validation leakage between crops of the same image");
ballot.Pairs.Add(new("panel", "a", lost, shifted));
var twoSources = QualityPreferences.Train(ballot);
Check(twoSources.Groups == 2 && twoSources.LeaveOneGroupOutAgreement is >= 0 and <= 1, "leave out one artwork at a time");
var mix = twoSources.Weights;
Check(new[] {mix.Structure, mix.Contours, mix.Color, mix.WeakestDecile}.Min() >= 0
    && Math.Abs(mix.Structure + mix.Contours + mix.Color + mix.WeakestDecile - 1) < 1e-8, "nonnegative personal weights sum to one");
Check(mix.Color > QualityWeights.Default.Color, "color preference moves the fitting-independent score");
Throws<InvalidDataException>(() => QualityPreferences.Train(ballot with { Metric="v0" }), "reject a mismatched evaluation version");
Throws<InvalidDataException>(() => QualityPreferences.Train(ballot with { Pairs = [new("only","tie",lost,shifted)] }), "do not learn preferences from ties");
var editSource = new FittingSettings { Regions = [new RegionSpec { X = .3 }], Extra = new() { ["refine"] = "high" } };
var draft = editSource.Copy();
draft.Extra.Clear();
draft.Regions![0].X = .9;
Check(editSource.Regions[0].X == .3 && editSource.Extra["refine"] == "high", "cancel settings editor without mutating source");
Check(lost.Score + 8 < shifted.Score && lost.Contours < shifted.Contours, "a missing thin line is penalized");
Check(lost.WorstPatch is { X: 24 } && heat.GetPixel(25,20).R > heat.GetPixel(1,20).R, "localize the damaged stroke");
var crop = PerceptualQuality.Compare(line, missing, new Rectangle(0,0,16,32));
Check(crop.Score == 100 && crop.WorstPatch == null, "crop ignores differences elsewhere");
var centered = PerceptualQuality.Compare(line, missing, new Rectangle(16,8,32,24));
Check(centered.WorstPatch is { X: 24, Y: >=8 }, "crop localization is in source coordinates");
Throws<ArgumentOutOfRangeException>(() => PerceptualQuality.Compare(line, tint, new Rectangle(0,0,65,32)), "reject invalid ROI");
Throws<ArgumentException>(() => PerceptualQuality.Compare(line, tint, new Rectangle(0,0,32,32), heat), "reject invalid heatmap size");
Throws<ArgumentException>(() => PerceptualQuality.Compare(line, tint, heatmap: line), "do not overwrite inputs");
using var odd = Solid(13,7,Color.FromArgb(75,11,100,200));
Throws<ArgumentException>(() => PerceptualQuality.Compare(line, odd), "reject mismatched images");
var identity = PerceptualQuality.Compare(odd,odd);
Check(identity.Score == 100 && identity.WhiteRmse == 0 && identity.MeanOklabDistance == 0, "odd RGBA identity");
using var clear = Solid(13,7,Color.Transparent);
using var hidden = Solid(13,7,Color.FromArgb(0,160,55,44));
using var black = Solid(13,7,Color.Black);
var invisible = PerceptualQuality.Compare(clear,hidden);
var absent = PerceptualQuality.Compare(black,clear);
Check(invisible.Score == 100 && invisible.AlphaOverlap == 100, "hidden RGB has no visible error");
Check(absent is { BlackRmse: 0, WhiteRmse: 255, AlphaOverlap: 0, Score: 0 }, "a missing black symbol cannot pass on a black background");

// A 16-subrow independent area renderer must integrate an ellipse within a pixel
// of its analytic area and place it at its specified continuous pixel center.
var disk = new ShapeData { Type="ellipse", X=19.15, Y=21.67, Rx=11.4, Ry=3.55, Angle=.67, A=1, R=255 };
using var drawn = FittingEngine.RenderExportPreview(new Size(41,43), [disk]);
double area = 0, momentX = 0, momentY = 0;
for (int y=0; y<drawn.Height; y++)
    for (int x=0; x<drawn.Width; x++)
    {
        double a = drawn.GetPixel(x,y).A / 255.0;
        area += a;
        momentX += (x+.5) * a;
        momentY += (y+.5) * a;
    }
Check(Math.Abs(area - Math.PI * disk.Rx * disk.Ry) < .2, "rotated ellipse area");
Check(Math.Abs(momentX / area - disk.X) < .03 && Math.Abs(momentY / area - disk.Y) < .03, "subpixel centroid");
using var overlap = FittingEngine.RenderExportPreview(new Size(41,43), [disk, disk with { R = 0, B = 255, A = .5 }]);
var pixel = overlap.GetPixel(19,21);
Check(pixel.A == 255 && Math.Abs(pixel.R - pixel.B) <= 1 && pixel.G == 0, "painter order and alpha");

var options = new FitSettingsDto { MaxDim=0, MaxShapes=160, Candidates=28, Speed=100, Seed=912, KernelId="aa" };
var bgra = new byte[] { 11, 22, 233, 255 };
var tiny = new FitRequest(bgra, 1, 1, 4, options with { KernelId="hard", MaxShapes=1, EnableEllipse=false, EnableLine=false });
var single = Fit(tiny);
Check(single.Shapes.Count == 1 && single.Shapes[0] is { R:233,G:22,B:11,Kind:"circle" }, "1×1 BGRA, circle only");
Check(single.Stats.Rmse == 0 && single.Shapes[0].Rx == single.Shapes[0].Ry, "exact byte reconstruction");
Throws<ArgumentException>(()=>Fit(tiny with { Stride=3 }), "reject short stride");
Throws<ArgumentException>(()=>Fit(tiny with { Height=2 }), "reject short buffer");
Check(Fit(tiny with {Settings=options with {MaxShapes=0}}).Shapes.Count == 0, "zero budget");
Check(Fit(tiny with { Settings=options with {EnableCircle=false, EnableEllipse=false, EnableLine=false} }).Stats.StopReason == "converged",
    "no enabled primitives");
Check(FittingEngine.ComputeFitSize(1,10000,new FittingSettings{MaxDim=5}).ScaledWidth==1, "extreme aspect ratio");
Check(new LpgsCore().Fit(tiny,null,new CancellationToken(true)).Stats.StopReason == "cancelled", "pre-cancelled");

using var target = Solid(101,71,Color.FromArgb(255,218,233,245));
using (var g = Graphics.FromImage(target))
{
    g.FillEllipse(Brushes.MidnightBlue, 12, 7, 62, 56);
    g.FillEllipse(Brushes.White, 26, 17, 41, 33);
    g.DrawBezier(Pens.DarkSlateBlue, 0, 13, 30, 64, 54, -8, 100, 48);
    g.DrawLine(Pens.Black, 1, 29, 100, 62);
}
int width=target.Width, height=target.Height;
byte[] bytes = Read(target);
byte[] saved = (byte[])bytes.Clone();
var request = new FitRequest(bytes,width,height,width*4,options);
var tasks=Enumerable.Range(0,3).Select(_ => Task.Run(()=> Fit(request))).ToArray();
Task.WaitAll(tasks);
var first=tasks[0].Result;
Check(tasks.All(t=>t.Result.Shapes.SequenceEqual(first.Shapes)), "seeded parallel instance determinism");
Check(bytes.SequenceEqual(saved) && first.Stats.ShapeCount == first.Shapes.Count && first.Shapes.Count==options.MaxShapes, "read-only input and budget");
Check(first.Shapes.All(s => s.Rx>0 && s.Ry>0 && s.Alpha is >0 and <=1 && double.IsFinite(s.Angle+s.X+s.Y+s.Rx+s.Ry)), "finite geometry and opacity");
int stride = width * 4 + 15;
var padded = new byte[(height-1)*stride+width*4];
for (int y=0;y<height;y++) Array.Copy(bytes,4*width*y,padded,y*stride,4*width);
Check(Fit(request with {Pixels=padded,Stride=stride}).Shapes.SequenceEqual(first.Shapes),"padded input, last row without padding");
Check(Fit(request with {Settings=options with {KernelId="hard",Extra=new Dictionary<string,string>{{"kernel","aa"}}}}).Shapes.SequenceEqual(first.Shapes),
    "host parameter overrides default kernel");
var callback = new List<FitProgress>();
using var cts=new CancellationTokenSource();
var interrupted = new LpgsCore().Fit(request,new InlineProgress(p=>{callback.Add(p); cts.Cancel();}),cts.Token);
Check(interrupted.Stats.StopReason=="cancelled" && interrupted.Shapes.Count>0 && interrupted.Shapes.Count<options.MaxShapes &&
    callback[^1].ShapeCount==interrupted.Shapes.Count && callback[^1].TargetShapes==options.MaxShapes, "cancel with consistent progress and partial output");
foreach(string kernel in new[]{"hard","aa","cone"})
{
    var result=Fit(request with {Settings=options with {KernelId=kernel}});
    using var engine = new FittingEngine { Settings = new FittingSettings
    {
        MaxDim=0,MaxShapes=options.MaxShapes,KernelId=kernel,Seed=options.Seed,Speed=100,Candidates=options.Candidates
    }};
    engine.LoadImage(target);
    using var done = new ManualResetEventSlim();
    engine.OnLoopExited += done.Set;
    engine.Start();
    Check(done.Wait(15000) && engine.InitialFitCompleted && engine.ShapeCount==128, $"{kernel} initial reserve");
    done.Reset();
    engine.StartPrecisionFit(0);
    Check(done.Wait(15000) && engine.AppliedShapes.SequenceEqual(result.Shapes.Select(Map)), $"{kernel} plugin/native parity");
    var rendered=Read(engine.CurrentImage!);
    engine.RebuildFromShapes(result.Shapes.Select(Map).ToList());
    Check(Math.Abs(engine.Rmse-result.Stats.Rmse)<.001 && rendered.SequenceEqual(Read(engine.CurrentImage!)), $"{kernel} stats and replay");
    using var preview=engine.RenderShapesOnly()!;
    Check(PerceptualQuality.Compare(target,preview).Score>50, $"{kernel} nonempty export");
    Check(engine.Undo() && engine.ShapeCount==128 && engine.Redo() && engine.ShapeCount==options.MaxShapes, $"{kernel} undo and redo");
    var ordered = engine.AppliedShapes.ToArray();
    int reclaimed = engine.OptimizeExistingAsync(.2).GetAwaiter().GetResult();
    var compact = engine.AppliedShapes.ToArray();
    Check(reclaimed == 32 && compact.Length == 128 &&
        compact.SequenceEqual(ordered.Where(s => compact.Contains(s))), $"{kernel} pruning preserves surviving layers in order");
    Check(engine.Undo() && engine.AppliedShapes.SequenceEqual(ordered) && engine.Redo() &&
        engine.AppliedShapes.SequenceEqual(compact), $"{kernel} pruning undo and redo");
    engine.Undo();
    engine.OptimizeExistingAsync(.2).GetAwaiter().GetResult();
    Check(engine.AppliedShapes.SequenceEqual(compact), $"{kernel} deterministic layer pruning");
    var partialBox = new Rectangle(0, 0, engine.ImageWidth/2, engine.ImageHeight);
    engine.SetPrecisionRoi(partialBox);
    bool IsInside(ShapeData s) => s.X >= partialBox.Left && s.X < partialBox.Right && s.Y >= partialBox.Top && s.Y < partialBox.Bottom;
    int removed = engine.OptimizeExistingAsync(.3,true).GetAwaiter().GetResult();
    Check(removed == (int)(compact.Count(IsInside) * .3) && engine.PrecisionRoi == partialBox &&
        engine.AppliedShapes.Where(s=>!IsInside(s)).SequenceEqual(compact.Where(s=>!IsInside(s))), $"{kernel} pruning respects region and keeps selection");
    var after = engine.AppliedShapes.ToArray();
    Throws<OperationCanceledException>(() => engine.OptimizeExistingAsync(.2, false, new CancellationToken(true)).GetAwaiter().GetResult(), $"{kernel} cancel reduction");
    Check(after.SequenceEqual(engine.AppliedShapes) && !engine.IsRunning, $"{kernel} cancellation is atomic");
}
var roi=Fit(request with {Settings=options with {Regions=[new RegionSpecDto{Name="focus",X=.2,Y=.2,W=.45,H=.5,Weight=1,Share=.35}],RepairShare=.15}});
var box=new RegionSpec{X=.2,Y=.2,W=.45,H=.5}.ToPixels(width,height);
Check(roi.Shapes.Count==160 && roi.Shapes.Skip(80).Take(56).Count(s=>box.Contains((int)s.X,(int)s.Y))>=53,"regional budget and constrained refinement");
using var glyph=Solid(53,43,Color.Transparent);
using (var g=Graphics.FromImage(glyph))
{
    g.FillEllipse(Brushes.Black,8,4,32,34);
    using var halo=new SolidBrush(Color.FromArgb(95,10,150,210));
    g.FillEllipse(halo,35,7,17,25);
}
var transparent = options with {PreserveTransparency=true, EdgeAwareMode=true,UseAlternateBg=true, MaxShapes=100};
var glyphReq = new FitRequest(Read(glyph),glyph.Width,glyph.Height,glyph.Width*4,transparent);
var icon=Fit(glyphReq);
using (var engine = new FittingEngine {Settings=new FittingSettings{PreserveTransparency=true,EdgeAwareMode=true,KernelId="aa"}})
{
    engine.LoadImage(glyph);
    engine.RebuildFromShapes(icon.Shapes.Select(Map).ToList());
    using var preview = engine.RenderShapesOnly()!;
    var q=PerceptualQuality.Compare(engine.TargetImage!,preview);
    Check(icon.Shapes.Count>0 && q.AlphaOverlap>96 && q.WhiteRmse<18, "black icon and translucent highlight survive white compositing");
    Check(Math.Abs(engine.Rmse-icon.Stats.Rmse)<.001 && engine.EdgePadding==2,"dual matte loss and 3% padding");
    var fromScreen=engine.ScreenRectToImageRect(new Point(14,16), new Point(54,56), 1, PointF.Empty,
        150, 140, new RectangleF(10,12,2*engine.ImageWidth,2*engine.ImageHeight));
    Check(fromScreen==new Rectangle(2,2,20,20),"padded ROI in screen and fitted coordinates");
    Check(engine.ProposeRegionAsync(new Rectangle(0,0,2,2)).GetAwaiter().GetResult()==null,
        "an empty alpha border cannot attract reassigned strokes");
    engine.Clear();
    Check(engine.CurrentImage!.GetPixel(0,0).A==0 && engine.ShapeCount==0 && engine.TotalError==engine.InitialError, "clear canvas and reset error");
}
var clearInput=new FitRequest(Read(hidden),hidden.Width,hidden.Height,hidden.Width*4,transparent);
Check(Fit(clearInput).Shapes.Count==0, "zero-alpha source converges immediately");
var mist=clearInput with { Pixels = Read(odd) };
Check(Fit(mist).Shapes.Count>0 && Fit(mist with { Settings=transparent with { Extra=new Dictionary<string,string>{{"matte","cutout"}} } }).Shapes.Count==0,
    "continuous alpha versus threshold matte");
foreach(string kind in new[]{"ellipse","line"})
{
    var res=Fit(request with {Settings=options with{EnableCircle=false, EnableEllipse=kind=="ellipse", EnableLine=kind=="line",
        Extra=new Dictionary<string,string>{{"refine","high"}}}});
    Check(res.Shapes.Count>0 && res.Shapes.All(s=>s.Kind==kind), $"only {kind} enabled");
}
Check(Fit(request with {Settings=options with{KernelId="hard",MaxShapes=16,Extra=new Dictionary<string,string>{{"strategy","classic"}}}}).Shapes.Count==16,"classic search compatibility");
using (var engine = new FittingEngine { Settings = new FittingSettings { KernelId="aa", MaxDim=0 } })
{
    var baseLayer = new ShapeData { Type="circle", X=12,Y=12,Radius=32,R=255,G=255,B=255,A=1 };
    var feature = new ShapeData { Type="ellipse", X=14,Y=10,Rx=1.2,Ry=5,A=1 };
    using var src = FittingEngine.RenderExportPreview(new Size(24,24),[baseLayer,feature]);
    engine.LoadImage(src);
    engine.ImportFit([baseLayer,baseLayer with { },feature],false,false);
    Check(engine.OptimizeExistingAsync(.34).GetAwaiter().GetResult()==1 &&
        engine.AppliedShapes.SequenceEqual(new[]{baseLayer,feature}), "fully hidden wash is removed before a visible thin line");
    Check(engine.OptimizeExistingAsync(.5, true).GetAwaiter().GetResult()==0 &&
        engine.ShapeCount==2, "missing selection cannot trigger global reduction");
}
using (var engine = new FittingEngine { Settings = new FittingSettings { KernelId="aa", MaxDim=0, Seed=91 } })
{
    engine.LoadImage(target);
    var firstLayers = first.Shapes.Select(Map).ToList();
    engine.ImportFit(firstLayers,false,false);
    var selectedArea = new Rectangle(17,18,33,23);
    RegionProposal? MakePlan(Rectangle r, double fraction=.10) =>
        engine.ProposeRegionAsync(r,fraction).GetAwaiter().GetResult();
    bool Inside(ShapeData s) => s.X>=selectedArea.Left && s.X<selectedArea.Right && s.Y>=selectedArea.Top && s.Y<selectedArea.Bottom;
    Check(MakePlan(Rectangle.Empty)==null && MakePlan(new Rectangle(Point.Empty,target.Size))==null,
        "no global reshuffle without a local selection");
    Check(MakePlan(new Rectangle(1,1,int.MaxValue,3))==null, "reject invalid region extents");
    Throws<ArgumentOutOfRangeException>(()=>MakePlan(selectedArea,double.NaN),"reject invalid region share");
    Throws<ArgumentOutOfRangeException>(()=>MakePlan(selectedArea,.26),"limit the fraction that can be reassigned");
    Throws<OperationCanceledException>(()=>engine.ProposeRegionAsync(selectedArea,.05,new CancellationToken(true))
        .GetAwaiter().GetResult(),"cancel a proposed transfer");
    var plan = MakePlan(selectedArea)!;
    var candidate = plan.CopyShapes();
    Check(plan.Count==160 && plan.Reassigned==16 && plan.Region==selectedArea &&
        candidate.TakeLast(16).All(Inside),"constant total and all 16 replacement centers inside the selected box");
    Check(engine.AppliedShapes.SequenceEqual(firstLayers) && !engine.CanRedo,"preview keeps the document unchanged");
    Check(candidate.Take(144).Where(Inside).SequenceEqual(firstLayers.Where(Inside)),
        "protect centers originally in the region");
    Check(candidate.SequenceEqual(MakePlan(selectedArea)!.CopyShapes()), "region plans are deterministic");
    var detached = plan.CopyShapes();
    detached[^1].X = -100;
    Check(engine.TryApplyRegionProposal(plan) && engine.AppliedShapes.SequenceEqual(candidate),
        "commit a proposal without sharing editable shapes");
    Check(!engine.TryApplyRegionProposal(plan),"a stale plan cannot replace newer work");
    Check(engine.Undo() && engine.AppliedShapes.SequenceEqual(firstLayers) &&
        engine.Redo() && engine.AppliedShapes.SequenceEqual(candidate), "one undo and redo restore both exact stacks");
    engine.LoadImage(target);
    engine.ImportFit(firstLayers,false,false);
    Check(!engine.TryApplyRegionProposal(plan), "reloading invalidates plans even with identical shapes");
    engine.Settings.Extra["strategy"]="classic";
    Throws<InvalidOperationException>(()=>MakePlan(selectedArea),"avoid silent switch from classic to detail");
}

string badModel = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.bad-model");
using (File.Open(badModel, FileMode.CreateNew)) { }
try
{
    Throws<InvalidDataException>(() => AlexDistance.Load(badModel), "reject empty network");
    using (var corrupt = File.OpenWrite(badModel)) corrupt.SetLength(9883410);
    Throws<InvalidDataException>(() => AlexDistance.Load(badModel), "reject wrong network parameters at valid length");
}
finally { File.Delete(badModel); }

if (Environment.GetEnvironmentVariable("LPGS_TEST_ALEX") is { Length: > 0 } network)
{
    var alex = AlexDistance.Load(network);
    static Bitmap Pattern(int shift)
    {
        var result = new Bitmap(79, 41);
        for (int y = 0; y < result.Height; y++)
            for (int x = 0; x < result.Width; x++)
                result.SetPixel(x, y, Color.FromArgb((x*13+y*3+shift*15)%256,
                    (x*7+y*11+61*shift)%256, (x*17+y*5)%256, (y*3+7*x)%256));
        return result;
    }
    using var p0 = Pattern(0);
    using var p1 = Pattern(1);
    var q = alex.Compare(p0, p1);
    Check(!q.Downsampled && !q.EdgeExtended && q.Width == 79 && q.Height == 41,
        "preserve odd neural evaluation size");
    // Direct LPIPS v0.1 Alex on the same two synthetic tensors in eval mode.
    Check(Math.Abs(q.Black - .0519611314) < .000002 && Math.Abs(q.White - .0441814549) < .000002 &&
        Math.Abs(q.Distance - .048071295) < .000002, "match both PyTorch backgrounds");
    Check(alex.Compare(p1,p0) == q, "symmetric neural distance");
    Check(alex.Compare(p0,p0).Distance == 0, "self neural distance");
    var tile = new Rectangle(1,5,54,33);
    using var t0 = p0.Clone(tile, PixelFormat.Format32bppArgb);
    using var t1 = p1.Clone(tile, PixelFormat.Format32bppArgb);
    Check(alex.Compare(p0, p1, tile) == alex.Compare(t0, t1), "neural ROI uses selected pixels only");
    var neuralTile = alex.Compare(p0, p1, new Rectangle(4,2,2,15));
    Check(neuralTile.Width == 32 && neuralTile.Height == 32 && neuralTile.EdgeExtended && !neuralTile.Downsampled &&
        double.IsFinite(neuralTile.Distance), "extend tiny neural crops");
    using var wide = new Bitmap(1921,55);
    using var matte = new Bitmap(1921,55);
    using (var brush = Graphics.FromImage(wide)) brush.Clear(Color.FromArgb(0,255,0,0));
    var edge = alex.Compare(wide, matte);
    Check(edge.Downsampled && edge.EdgeExtended && edge.Width == 960 && edge.Height == 32 && edge.Distance == 0,
        "zero-alpha RGB is ignored during neural resizing");
    Throws<OperationCanceledException>(()=>alex.Compare(p0,p1,cancellationToken:new CancellationToken(true)),
        "neural comparison cancellation");
    Throws<ArgumentOutOfRangeException>(()=>alex.Compare(p0,p1,new Rectangle(1,1,int.MaxValue,1)),
        "invalid neural ROI");
    Throws<ArgumentException>(()=>alex.Compare(wide,p0), "different neural frame sizes");
}

Console.WriteLine($"All {passed} checks passed.");

sealed class InlineProgress(Action<FitProgress> report) : IProgress<FitProgress>
{
    public void Report(FitProgress value) => report(value);
}
