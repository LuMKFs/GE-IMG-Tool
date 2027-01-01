using GE_IMG_Tool.Lpgs;

namespace LPGS.Quality;

internal static class Preferences
{
    public static void Train(string input, string output)
    {
        var summary = QualityPreferences.Train(Program.Load<QualityBallot>(input));
        Directory.CreateDirectory(output);
        Program.Save(Path.Combine(output, "weights.json"), summary.Weights);
        Program.Save(Path.Combine(output, "validation.json"), summary);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(summary, Program.Json));
    }
}
