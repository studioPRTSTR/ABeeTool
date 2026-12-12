// #! csharp
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;


HardInsulationLine.Run(RhinoDoc.ActiveDoc);


// A cut through a corner: points on the KeepSign side of the line through Origin along Dir are kept.
struct CutLine
{
    public Point3d Origin;
    public Vector3d Dir;
    public int KeepSign;

    public CutLine(Point3d origin, Vector3d dir, int keepSign)
    {
        Origin = origin;
        Dir = dir;
        KeepSign = keepSign;
    }
}


// Hard insulation (rigid board): a zig-zag between the two edges of the band.
// At 60 degrees every stroke leans 60 deg against the path, so the zig-zag is a row of equilateral triangles.
static class HardInsulationLine
{
    const string PluginName = "ABeeTool";
    const string ConfigFilename = "HardInsulationLine.json";

    static string LayerName = "A_Insulation_02";
    static double DefaultWidth = 0.5;
    static double DefaultAngle = 60.0;
    static bool ContinuousRhythm = true;

    const double SharpAngleDeg = 15.0;
    const double MaxMiterReachFactor = 4.0;


    static IEnumerable<string> ConfigCandidates(string scriptPath)
    {
        yield return Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData), PluginName, ConfigFilename);

        string assemblyDir = null;
        try { assemblyDir = Path.GetDirectoryName(typeof(HardInsulationLine).Assembly.Location); } catch (Exception) { }
        if (!string.IsNullOrEmpty(assemblyDir))
            yield return Path.Combine(assemblyDir, ConfigFilename);

        string scriptDir = Path.GetDirectoryName(scriptPath);
        if (!string.IsNullOrEmpty(scriptDir))
            yield return Path.Combine(scriptDir, ConfigFilename);
    }


    static void LoadConfig([CallerFilePath] string scriptPath = "")
    {
        try
        {
            string configPath = ConfigCandidates(scriptPath).FirstOrDefault(File.Exists);
            if (configPath == null)
                return;

            string json = File.ReadAllText(configPath);

            LayerName = ReadString(json, "layer_name", LayerName);
            DefaultWidth = ReadNumber(json, "default_width", DefaultWidth);
            DefaultAngle = ReadNumber(json, "default_angle", DefaultAngle);
            ContinuousRhythm = ReadBool(json, "continuous_rhythm", ContinuousRhythm);
        }
        catch (Exception)
        {
        }
    }

    static string ReadString(string json, string key, string fallback)
    {
        var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
        return m.Success ? Regex.Unescape(m.Groups[1].Value) : fallback;
    }

    static double ReadNumber(string json, string key, double fallback)
    {
        var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*([-+0-9.eE]+)");
        if (m.Success &&
            double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            return v;
        return fallback;
    }

    static bool ReadBool(string json, string key, bool fallback)
    {
        var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(true|false)");
        return m.Success ? m.Groups[1].Value == "true" : fallback;
    }


    static int EnsureLayer(RhinoDoc doc, string layerName, System.Drawing.Color color)
    {
        int layerIndex = doc.Layers.FindByFullPath(layerName, -1);
        if (layerIndex >= 0)
            return layerIndex;
        int sep = layerName.LastIndexOf("::", StringComparison.Ordinal);
        var layer = new Layer
        {
            Name = sep < 0 ? layerName : layerName.Substring(sep + 2),
            Color = color,
            PlotWeight = 0.13,
        };
        if (sep >= 0)
            layer.ParentLayerId = doc.Layers[EnsureLayer(doc, layerName.Substring(0, sep), color)].Id;
        return doc.Layers.Add(layer);
    }


    static Curve GetPathCurve()
    {
        var go = new GetObject();
        go.SetCommandPrompt("Select a path curve for the hard insulation (Enter to draw a new polyline instead)");
        go.GeometryFilter = ObjectType.Curve;
        go.AcceptNothing(true);
        GetResult result = go.Get();

        if (result == GetResult.Object)
            return go.Object(0).Curve()?.DuplicateCurve();

        if (result == GetResult.Nothing)
        {
            if (RhinoGet.GetPolyline(out Polyline polyline) != Result.Success || polyline == null || polyline.Count < 2)
                return null;
            return polyline.ToPolylineCurve();
        }

        return null;
    }


    static bool GetSettings(out double width, out double angleDeg, out bool continuousRhythm)
    {
        width = DefaultWidth;
        angleDeg = DefaultAngle;
        continuousRhythm = ContinuousRhythm;

        var optAngle = new OptionDouble(DefaultAngle, 10.0, 89.0);
        var optRhythm = new OptionToggle(ContinuousRhythm, "Restart", "Continuous");

        var gn = new GetNumber();
        gn.SetCommandPrompt("Width of the insulation band");
        gn.SetDefaultNumber(DefaultWidth);
        gn.SetLowerLimit(0.001, false);
        gn.AcceptNothing(true);

        while (true)
        {
            gn.ClearCommandOptions();
            gn.AddOptionDouble("Angle", ref optAngle, "Angle of the strokes against the path (60 = equilateral)");
            gn.AddOptionToggle("Rhythm", ref optRhythm);

            GetResult res = gn.Get();
            if (res == GetResult.Option)
                continue;
            if (res == GetResult.Number)
            {
                width = gn.Number();
                break;
            }
            if (res == GetResult.Nothing)
                break;
            return false;
        }

        angleDeg = optAngle.CurrentValue;
        continuousRhythm = optRhythm.CurrentValue;
        return true;
    }


    static Vector3d PerpXY(Vector3d tangent)
    {
        Vector3d perp = Vector3d.CrossProduct(tangent, Vector3d.ZAxis);
        if (perp.IsTiny())
            perp = Vector3d.CrossProduct(tangent, Vector3d.XAxis);
        perp.Unitize();
        return perp;
    }


    static double Side(Point3d x, CutLine cut) => Vector3d.CrossProduct(cut.Dir, x - cut.Origin).Z * cut.KeepSign;


    static int SideOfLine(Point3d x, Point3d p, Vector3d m)
    {
        double c = Vector3d.CrossProduct(m, x - p).Z;
        if (c > 1e-12) return 1;
        if (c < -1e-12) return -1;
        return 0;
    }


    static double CrossingParam(CutLine cut, Point3d q, Vector3d dir)
    {
        double denom = Vector3d.CrossProduct(cut.Dir, dir).Z;
        if (Math.Abs(denom) < 1e-12)
            return double.PositiveInfinity;
        return Vector3d.CrossProduct(cut.Dir, cut.Origin - q).Z / denom;
    }


    // Miter: both segments are cut along the bisector of the corner.
    static void MiterCuts(Point3d p1, Vector3d tanIn, Vector3d tanOut, out CutLine endOfA, out CutLine startOfB)
    {
        Vector3d a = -tanIn;
        Vector3d b = tanOut;
        double theta = Vector3d.VectorAngle(a, b);

        Vector3d m = a + b;
        if (m.Length < 1e-9)
            m = PerpXY(tanIn);
        else
            m.Unitize();

        endOfA = new CutLine(p1, m, SideOfLine(p1 - tanIn, p1, m));
        startOfB = new CutLine(p1, m, SideOfLine(p1 + tanOut, p1, m));

        double thetaDeg = RhinoMath.ToDegrees(theta);
        if (thetaDeg < SharpAngleDeg)
            RhinoApp.WriteLine("HardInsulationLine: very sharp corner ({0:0.#} deg) at {1}.", thetaDeg, p1);
    }


    static CutLine EndCap(Point3d p, Vector3d tangent, bool isStart)
    {
        Vector3d m = PerpXY(tangent);
        Point3d inside = isStart ? p + tangent : p - tangent;
        return new CutLine(p, m, SideOfLine(inside, p, m));
    }


    static double CutReach(CutLine cut, Point3d endPt, Vector3d tangent, double halfWidth, double width)
    {
        Vector3d perp = PerpXY(tangent);
        double reach = 0.0;
        foreach (double e in new[] { -halfWidth, halfWidth })
        {
            double u = CrossingParam(cut, endPt + perp * e, tangent);
            reach = Math.Max(reach, Math.Abs(u));
        }
        double max = MaxMiterReachFactor * width;
        return double.IsInfinity(reach) || reach > max ? max : reach;
    }


    static void FrameAt(Curve seg, double s, double length, out Point3d pt, out Vector3d perp)
    {
        Vector3d tangent;
        if (s < 0.0)
        {
            tangent = seg.TangentAtStart;
            pt = seg.PointAtStart + tangent * s;
        }
        else if (s > length)
        {
            tangent = seg.TangentAtEnd;
            pt = seg.PointAtEnd + tangent * (s - length);
        }
        else
        {
            if (!seg.LengthParameter(s, out double t))
                t = seg.Domain.Max;
            pt = seg.PointAt(t);
            tangent = seg.TangentAt(t);
        }
        perp = PerpXY(tangent);
    }


    // Keeps the part of the open polyline that lies on the kept side of the cut.
    // At a very sharp corner the zig-zag can cross the cut more than once: the longest piece is kept.
    static List<Point3d> ClipPolyline(List<Point3d> pts, CutLine cut)
    {
        var pieces = new List<List<Point3d>>();
        List<Point3d> current = null;
        for (int i = 0; i < pts.Count; i++)
        {
            double d = Side(pts[i], cut);
            if (i > 0)
            {
                double dPrev = Side(pts[i - 1], cut);
                if ((dPrev < 0.0) != (d < 0.0))
                {
                    double t = dPrev / (dPrev - d);
                    Point3d x = pts[i - 1] + (pts[i] - pts[i - 1]) * t;
                    if (d >= 0.0)
                    {
                        current = new List<Point3d> { x };
                        pieces.Add(current);
                    }
                    else if (current != null)
                    {
                        current.Add(x);
                        current = null;
                    }
                }
            }
            if (d >= 0.0)
            {
                if (current == null)
                {
                    current = new List<Point3d>();
                    pieces.Add(current);
                }
                current.Add(pts[i]);
            }
        }

        double PieceLength(List<Point3d> p) => p.Zip(p.Skip(1), (a, b) => a.DistanceTo(b)).Sum();
        return pieces.Count == 0 ? new List<Point3d>() : pieces.OrderByDescending(PieceLength).First();
    }


    static List<Point3d> BuildSegmentZigZag(Curve seg, double width, double step, double phase,
                                            CutLine startCut, CutLine endCut)
    {
        var pts = new List<Point3d>();

        double length = seg.GetLength();
        if (length <= RhinoMath.ZeroTolerance)
            return pts;

        double halfWidth = 0.5 * width;
        double reachStart = CutReach(startCut, seg.PointAtStart, seg.TangentAtStart, halfWidth, width);
        double reachEnd = CutReach(endCut, seg.PointAtEnd, seg.TangentAtEnd, halfWidth, width);
        double sMin = -reachStart - 2.0 * step;
        double sMax = length + reachEnd + 2.0 * step;

        int jMin = (int)Math.Floor((phase + sMin) / step);
        int jMax = (int)Math.Ceiling((phase + sMax) / step);

        // On a curved segment the strokes are split, so they follow the curve.
        int subdivisions = seg.IsLinear() ? 1 : 8;

        for (int j = jMin; j < jMax; j++)
        {
            double sideA = (j & 1) == 0 ? 1.0 : -1.0;
            for (int k = 0; k < subdivisions; k++)
            {
                double f = (double)k / subdivisions;
                FrameAt(seg, (j + f) * step - phase, length, out Point3d pt, out Vector3d perp);
                pts.Add(pt + perp * (sideA * (1.0 - 2.0 * f) * halfWidth));
            }
        }
        {
            double side = (jMax & 1) == 0 ? 1.0 : -1.0;
            FrameAt(seg, jMax * step - phase, length, out Point3d pt, out Vector3d perp);
            pts.Add(pt + perp * (side * halfWidth));
        }

        pts = ClipPolyline(pts, startCut);
        pts = ClipPolyline(pts, endCut);
        return pts;
    }


    static List<Curve> GetSegments(Curve path, double tol)
    {
        var segments = new List<Curve>();
        if (path.TryGetPolyline(out Polyline polyline))
        {
            for (int i = 0; i < polyline.SegmentCount; i++)
            {
                Line line = polyline.SegmentAt(i);
                if (line.Length > tol)
                    segments.Add(new LineCurve(line));
            }
            return segments;
        }

        Curve[] pieces = path.DuplicateSegments();
        if (pieces != null && pieces.Length > 0)
            segments.AddRange(pieces.Where(c => c.GetLength() > tol));
        else
            segments.Add(path);
        return segments;
    }


    public static Polyline BuildPattern(Curve path, double width, double angleDeg, bool continuousRhythm)
    {
        double tol = RhinoMath.SqrtEpsilon * Math.Max(1.0, width);
        double step = width / Math.Tan(RhinoMath.ToRadians(angleDeg));

        List<Curve> segments = GetSegments(path, tol);
        int n = segments.Count;
        var result = new Polyline();
        if (n == 0)
            return result;

        bool closed = path.IsClosed;
        var startCuts = new CutLine[n];
        var endCuts = new CutLine[n];

        for (int i = 0; i < n; i++)
        {
            if (i == 0 && !closed)
                continue;
            int prev = (i - 1 + n) % n;
            MiterCuts(segments[i].PointAtStart, segments[prev].TangentAtEnd, segments[i].TangentAtStart,
                      out endCuts[prev], out startCuts[i]);
        }

        if (!closed)
        {
            startCuts[0] = EndCap(segments[0].PointAtStart, segments[0].TangentAtStart, true);
            endCuts[n - 1] = EndCap(segments[n - 1].PointAtEnd, segments[n - 1].TangentAtEnd, false);
        }

        // One zig-zag per segment, cut at the corners; the pieces meet on the miter line and are joined there.
        double cumulative = 0.0;
        for (int i = 0; i < n; i++)
        {
            double phase;
            if (continuousRhythm)
            {
                phase = cumulative;
            }
            else
            {
                double startOffset = CrossingParam(startCuts[i], segments[i].PointAtStart, segments[i].TangentAtStart);
                phase = double.IsInfinity(startOffset) ? 0.0 : -startOffset;
            }

            foreach (Point3d p in BuildSegmentZigZag(segments[i], width, step, phase, startCuts[i], endCuts[i]))
            {
                if (result.Count == 0 || result[result.Count - 1].DistanceTo(p) > tol)
                    result.Add(p);
            }
            cumulative += segments[i].GetLength();
        }

        if (closed && result.Count > 2 && result[0].DistanceTo(result[result.Count - 1]) > tol)
            result.Add(result[0]);

        return result;
    }


    public static void Run(RhinoDoc doc)
    {
        LoadConfig();

        Curve path = GetPathCurve();
        if (path == null)
        {
            RhinoApp.WriteLine("Cancelled.");
            return;
        }

        if (!GetSettings(out double width, out double angleDeg, out bool continuousRhythm))
        {
            RhinoApp.WriteLine("Cancelled.");
            return;
        }

        Polyline zigzag = BuildPattern(path, width, angleDeg, continuousRhythm);
        if (zigzag.Count < 2)
        {
            RhinoApp.WriteLine("HardInsulationLine: could not build the zig-zag.");
            return;
        }

        uint undoRecord = doc.BeginUndoRecord("Hard insulation line");
        try
        {
            int layerIndex = EnsureLayer(doc, LayerName, System.Drawing.Color.FromArgb(255, 120, 170, 255));
            var attrs = new ObjectAttributes { LayerIndex = layerIndex };
            doc.Objects.AddPolyline(zigzag, attrs);
        }
        finally
        {
            if (undoRecord != 0)
                doc.EndUndoRecord(undoRecord);
        }

        doc.Views.Redraw();

        RhinoApp.WriteLine("HardInsulationLine: zig-zag ({0:0.#} deg) added on layer '{1}'.", angleDeg, LayerName);
    }
}
