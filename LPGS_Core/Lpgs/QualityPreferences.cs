using System.IO;

namespace GE_IMG_Tool.Lpgs;

/// <summary>A blinded A/B vote. Keep all crops and variants of one artwork in the same group.</summary>
public sealed record QualityVote(string Group, string Choice, QualityReport A, QualityReport B);

/// <summary>Versioned, image-free export of a blind comparison.</summary>
public sealed record QualityBallot(string Metric, List<QualityVote> Pairs);

/// <summary>Held-out agreement is undefined when there is only one source artwork.</summary>
public sealed record QualityCalibration(string Metric, int Votes, int Ties, int Groups,
    double StandardAgreement, double? LeaveOneGroupOutAgreement, QualityWeights Weights);

/// <summary>
/// A personal four-component ranking model. Fit the component mix by regularized
/// pairwise logistic regression, leaving the coverage gate and standard metric fixed.
/// </summary>
public static class QualityPreferences
{
    public static QualityCalibration Train(QualityBallot data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Metric != PerceptualQuality.Version)
            throw new InvalidDataException("盲测记录与当前评估版本不一致。");
        if (data.Pairs == null || data.Pairs.Any(v => v == null || string.IsNullOrWhiteSpace(v.Group)
            || v.Choice is not ("a" or "b" or "tie") || v.A == null || v.B == null))
            throw new InvalidDataException("盲测记录缺少图片分组、选择或评估数据。");
        var votes = data.Pairs.Where(v => v.Choice != "tie").ToArray();
        if (votes.Length == 0) throw new InvalidDataException("至少需要一次非平票选择。");
        var weights = Learn(votes);
        var groups = votes.GroupBy(v => v.Group).ToArray();
        // Keep every crop of a source together. The UI can still use the learned mix for
        // a large import without the quadratic cost of exhaustive cross-validation.
        double? heldOut = null;
        if (groups.Length is > 1 and <= 100 && votes.Length <= 5000)
        {
            double sum = 0;
            foreach (var group in groups)
            {
                var fold = Learn(votes.Where(v => v.Group != group.Key));
                sum += group.Sum(v => Agreement(fold, v));
            }
            heldOut = Math.Round(sum / votes.Length, 4);
        }
        return new QualityCalibration(data.Metric, votes.Length, data.Pairs.Count - votes.Length, groups.Length,
            Math.Round(votes.Average(v => Agreement(QualityWeights.Default, v)), 4), heldOut, weights);
    }

    private static double Agreement(QualityWeights weights, QualityVote vote)
    {
        double d = weights.Evaluate(vote.A) - weights.Evaluate(vote.B);
        if (Math.Abs(d)<.001) return .5;
        return (d>0)==(vote.Choice=="a") ? 1 : 0;
    }

    private static double[] Features(QualityReport report)
    {
        double[] values = [report.Structure, report.Contours, report.Color, report.WeakestDecile];
        if (!double.IsFinite(report.MatteFactor) || report.MatteFactor is <0 or >1 ||
            values.Any(x => !double.IsFinite(x) || x is <0 or >100))
            throw new InvalidDataException("评分分项超出范围。");
        return values.Select(x=>x*report.MatteFactor).ToArray();
    }

    private static QualityWeights Learn(IEnumerable<QualityVote> votes)
    {
        const double prior = 2;
        var basis = QualityWeights.Default;
        double[] start = [basis.Structure,basis.Contours,basis.Color,basis.WeakestDecile];
        var w = (double[])start.Clone();
        var rows = new List<double[]>();
        foreach (var vote in votes)
        {
            var a = Features(vote.A);
            var b = Features(vote.B);
            var d = a.Zip(b,(x,y)=>vote.Choice=="a" ? x-y : y-x).ToArray();
            double scale = Math.Max(5,Math.Sqrt(d.Sum(x=>x*x))/3);
            for (int i=0;i<4;i++) d[i] /= scale;
            rows.Add(d);
        }
        double step = 1 / (prior + .25*rows.Sum(row=>row.Sum(x=>x*x)));
        for (int iteration=0;iteration<800;iteration++)
        {
            var grad = new double[4];
            for (int i=0;i<4;i++) grad[i] = prior*(w[i]-start[i]);
            foreach (var row in rows)
            {
                double z = 0;
                for (int i=0;i<4;i++) z += w[i]*row[i];
                double residual = -1/(1+Math.Exp(z));
                for (int i=0;i<4;i++) grad[i] += residual*row[i];
            }
            for (int i=0;i<4;i++) w[i] -= step*grad[i];
            // Euclidean projection onto the nonnegative unit simplex.
            double prefix=0,offset=0;
            int count=0;
            foreach (double x in w.OrderDescending())
            {
                prefix+=x;
                double theta=(prefix-1)/++count;
                if (x>theta) offset=theta;
            }
            for (int i=0;i<4;i++) w[i]=Math.Max(0,w[i]-offset);
        }
        return new QualityWeights(w[0],w[1],w[2],w[3]);
    }
}
