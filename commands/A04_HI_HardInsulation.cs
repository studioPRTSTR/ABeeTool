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


enum CornerMode
{
    Miter,
    ButtIncoming,
    ButtOutgoing,
}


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
// Corners work like A03_BI_BattInsulation: Miter, ButtIncoming, ButtOutgoing.
static class HardInsulationLine
{
    const string PluginName = "ABeeTool";
    const string ConfigFilename = "HardInsulationLine.json";

    static string LayerName = "A_Insulation_02";
    static double DefaultWidth = 0.5;
    static double DefaultAngle = 60.0;
    static bool ContinuousRhythm = true;
    static bool AlignEdge = false;
    static CornerMode DefaultCornerMode = CornerMode.Miter;

    static readonly string[] CornerModeNames = { "Miter", "ButtIncoming", "ButtOutgoing" };

    const double SharpAngleDeg = 15.0;
    const double ButtMinTurnDeg = 15.0;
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
            AlignEdge = ReadString(json, "alignment", AlignEdge ? "edge" : "center").ToLowerInvariant() == "edge";

            switch (ReadString(json, "corner_mode", "").ToLowerInvariant().Replace("_", ""))
            {
                case "miter": DefaultCornerMode = CornerMode.Miter; break;
                case "buttincoming": DefaultCornerMode = CornerMode.ButtIncoming; break;
                case "buttoutgoing": DefaultCornerMode = CornerMode.ButtOutgoing; break;
            }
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


    static void ClearLayer(RhinoDoc doc, string layerName)
    {
        int layerIndex = doc.Layers.FindByFullPath(layerName, -1);
        if (layerIndex < 0)
            return;
        var existing = doc.Objects
            .Where(obj => obj.Attributes.LayerIndex == layerIndex)
            .Select(obj => obj.Id)
            .ToList();
        foreach (Guid objId in existing)
            doc.Objects.Delete(objId, true);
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


    static bool GetSettings(out double width, out double angleDeg, out CornerMode cornerMode,
                            out bool continuousRhythm, out bool alignEdge, out bool debugDraw)
    {
        width = DefaultWidth;
        angleDeg = DefaultAngle;
        cornerMode = DefaultCornerMode;
        continuousRhythm = ContinuousRhythm;
        alignEdge = AlignEdge;
        debugDraw = false;

        var optAngle = new OptionDouble(DefaultAngle, 10.0, 89.0);
        var optRhythm = new OptionToggle(ContinuousRhythm, "Restart", "Continuous");
        // Center: the curve runs through the middle of the band. Edge: the curve is one edge of the band.
        var optAlign = new OptionToggle(AlignEdge, "Center", "Edge");
        var optDebug = new OptionToggle(false, "Off", "On");
        int cornerIndex = (int)DefaultCornerMode;

        var gn = new GetNumber();
        gn.SetCommandPrompt("Width of the insulation band");
        gn.SetDefaultNumber(DefaultWidth);
        gn.SetLowerLimit(0.001, false);
        gn.AcceptNothing(true);

        while (true)
        {
            gn.ClearCommandOptions();
            gn.AddOptionDouble("Angle", ref optAngle, "Angle of the strokes against the path (60 = equilateral)");
            int cornerOpt = gn.AddOptionList("Corner", CornerModeNames, cornerIndex);
            gn.AddOptionToggle("Rhythm", ref optRhythm);
            gn.AddOptionToggle("Align", ref optAlign);
            gn.AddOptionToggle("DebugDraw", ref optDebug);

            GetResult res = gn.Get();
            if (res == GetResult.Option)
            {
                if (gn.OptionIndex() == cornerOpt)
                    cornerIndex = gn.Option().CurrentListOptionIndex;
                continue;
            }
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
        cornerMode = (CornerMode)cornerIndex;
        continuousRhythm = optRhythm.CurrentValue;
        alignEdge = optAlign.CurrentValue;
        debugDraw = optDebug.CurrentValue;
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


    // +1 if the point lies on the right of the curve (the side PerpXY points to), -1 if on the left.
    static int SideOfCurve(Curve path, Point3d pt)
    {
        if (!path.ClosestPoint(pt, out double t))
            return 1;
        Vector3d v = pt - path.PointAt(t);
        return v * PerpXY(path.TangentAt(t)) >= 0.0 ? 1 : -1;
    }


    // The curve moved sideways by distance to the given side (+1 right, -1 left), with sharp corners.
    static Curve OffsetToSide(Curve path, double distance, int side, double tol)
    {
        foreach (double d in new[] { distance, -distance })
        {
            Curve[] pieces = path.Offset(Plane.WorldXY, d, tol, CurveOffsetCornerStyle.Sharp);
            if (pieces == null || pieces.Length == 0)
                continue;
            Curve[] joined = Curve.JoinCurves(pieces, tol);
            Curve offset = (joined != null && joined.Length > 0 ? joined : pieces).OrderByDescending(c => c.GetLength()).First();
            if (SideOfCurve(path, offset.PointAtNormalizedLength(0.5)) == side)
                return offset;
        }
        return null;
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


    static void AddDebugCut(List<Line> debugLines, CutLine cut, double halfLength)
    {
        if (debugLines != null)
            debugLines.Add(new Line(cut.Origin - cut.Dir * halfLength, cut.Origin + cut.Dir * halfLength));
    }


    static Vector3d GetBisector(Vector3d tanIn, Vector3d tanOut, out double theta)
    {
        Vector3d a = -tanIn;
        Vector3d b = tanOut;
        theta = Vector3d.VectorAngle(a, b);

        Vector3d m = a + b;
        if (m.Length < 1e-9)
            return PerpXY(tanIn);
        m.Unitize();
        return m;
    }


    // Miter: both segments are cut along the bisector of the corner.
    static void MiterCuts(Point3d p1, Vector3d tanIn, Vector3d tanOut, double halfWidth,
                          out CutLine endOfA, out CutLine startOfB, List<Line> debugLines)
    {
        Vector3d m = GetBisector(tanIn, tanOut, out double theta);

        double sinHalf = Math.Sin(0.5 * theta);
        double halfLength = sinHalf > 1e-9 ? halfWidth / sinHalf : double.PositiveInfinity;

        int keepA = SideOfLine(p1 - tanIn, p1, m);
        int keepB = SideOfLine(p1 + tanOut, p1, m);

        endOfA = new CutLine(p1, m, keepA);
        startOfB = new CutLine(p1, m, keepB);

        double thetaDeg = RhinoMath.ToDegrees(theta);
        if (thetaDeg < SharpAngleDeg)
            RhinoApp.WriteLine("HardInsulationLine: very sharp corner ({0:0.#} deg) at {1} - miter tip is capped.", thetaDeg, p1);

        if (debugLines != null)
        {
            double shown = Math.Min(halfLength, MaxMiterReachFactor * 2.0 * halfWidth);
            RhinoApp.WriteLine(string.Format(
                "  miter {0}: theta={1:0.###} deg, m={2}, keepA={3}, keepB={4}, cutHalfLength={5:0.####}",
                p1, thetaDeg, m, keepA, keepB, halfLength));
            AddDebugCut(debugLines, endOfA, shown);
        }
    }


    // Butt: one segment runs through the corner, the other one stops at its edge.
    static void ButtCuts(Point3d p1, Vector3d tanIn, Vector3d tanOut, double halfWidth, bool incomingRunsThrough,
                         out CutLine endOfA, out CutLine startOfB, List<Line> debugLines)
    {
        Vector3d nToB = PerpXY(tanIn);
        if (nToB * tanOut < 0.0)
            nToB = -nToB;
        Vector3d nToA = PerpXY(tanOut);
        if (nToA * -tanIn < 0.0)
            nToA = -nToA;

        if (incomingRunsThrough)
        {
            Point3d farEdgeB = p1 - nToA * halfWidth;
            endOfA = new CutLine(farEdgeB, tanOut, SideOfLine(farEdgeB + nToA, farEdgeB, tanOut));
            Point3d nearEdgeA = p1 + nToB * halfWidth;
            startOfB = new CutLine(nearEdgeA, tanIn, SideOfLine(nearEdgeA + nToB, nearEdgeA, tanIn));
        }
        else
        {
            Point3d nearEdgeB = p1 + nToA * halfWidth;
            endOfA = new CutLine(nearEdgeB, tanOut, SideOfLine(nearEdgeB + nToA, nearEdgeB, tanOut));
            Point3d farEdgeA = p1 - nToB * halfWidth;
            startOfB = new CutLine(farEdgeA, tanIn, SideOfLine(farEdgeA + nToB, farEdgeA, tanIn));
        }

        if (debugLines != null)
        {
            double sinTheta = Math.Abs(Vector3d.CrossProduct(tanIn, tanOut).Z);
            double shown = Math.Min(2.0 * halfWidth / sinTheta + halfWidth, MaxMiterReachFactor * 2.0 * halfWidth);
            RhinoApp.WriteLine(string.Format(
                "  butt {0}: runsThrough={1}, nToA={2}, nToB={3}, keepA={4}, keepB={5}",
                p1, incomingRunsThrough ? "incoming" : "outgoing", nToA, nToB, endOfA.KeepSign, startOfB.KeepSign));
            AddDebugCut(debugLines, endOfA, shown);
            AddDebugCut(debugLines, startOfB, shown);
        }
    }


    // Returns true if the corner is mitered (then the two zig-zags meet on the miter line and are joined).
    static bool CornerCuts(Point3d p1, Vector3d tanIn, Vector3d tanOut, double halfWidth, CornerMode mode,
                           out CutLine endOfA, out CutLine startOfB, List<Line> debugLines)
    {
        if (mode != CornerMode.Miter)
        {
            double thetaDeg = RhinoMath.ToDegrees(Vector3d.VectorAngle(-tanIn, tanOut));
            if (thetaDeg >= SharpAngleDeg && 180.0 - thetaDeg >= ButtMinTurnDeg)
            {
                ButtCuts(p1, tanIn, tanOut, halfWidth, mode == CornerMode.ButtIncoming,
                         out endOfA, out startOfB, debugLines);
                return false;
            }
            RhinoApp.WriteLine("HardInsulationLine: no butt joint possible at {0} ({1:0.#} deg) - using miter.", p1, thetaDeg);
        }

        MiterCuts(p1, tanIn, tanOut, halfWidth, out endOfA, out startOfB, debugLines);
        return true;
    }


    static CutLine EndCap(Point3d p, Vector3d tangent, bool isStart, double halfWidth, List<Line> debugLines)
    {
        Vector3d m = PerpXY(tangent);
        Point3d inside = isStart ? p + tangent : p - tangent;
        var cut = new CutLine(p, m, SideOfLine(inside, p, m));
        AddDebugCut(debugLines, cut, halfWidth);
        return cut;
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

        if (length < reachStart + reachEnd)
            RhinoApp.WriteLine(
                "HardInsulationLine: segment at {0} is shorter than its two cuts reach ({1:0.###} < {2:0.###}) - the corner may look approximate.",
                seg.PointAtStart, length, reachStart + reachEnd);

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


    static void Append(Polyline target, IEnumerable<Point3d> pts, double tol)
    {
        foreach (Point3d p in pts)
        {
            if (target.Count == 0 || target[target.Count - 1].DistanceTo(p) > tol)
                target.Add(p);
        }
    }


    // One zig-zag per segment, cut at the corners. At a mitered corner the two zig-zags meet on the
    // miter line and are joined into one polyline; at a butt corner they stay separate.
    public static List<Polyline> BuildPattern(Curve path, double width, double angleDeg, CornerMode cornerMode,
                                              bool continuousRhythm, List<Line> debugLines = null)
    {
        double halfWidth = 0.5 * width;
        double tol = RhinoMath.SqrtEpsilon * Math.Max(1.0, width);
        double step = width / Math.Tan(RhinoMath.ToRadians(angleDeg));

        var result = new List<Polyline>();
        List<Curve> segments = GetSegments(path, tol);
        int n = segments.Count;
        if (n == 0)
            return result;

        bool closed = path.IsClosed;
        var startCuts = new CutLine[n];
        var endCuts = new CutLine[n];
        var mitered = new bool[n];   // mitered[i]: the corner at the start of segment i

        for (int i = 0; i < n; i++)
        {
            if (i == 0 && !closed)
                continue;
            int prev = (i - 1 + n) % n;
            mitered[i] = CornerCuts(segments[i].PointAtStart, segments[prev].TangentAtEnd, segments[i].TangentAtStart,
                                    halfWidth, cornerMode, out endCuts[prev], out startCuts[i], debugLines);
        }

        if (!closed)
        {
            startCuts[0] = EndCap(segments[0].PointAtStart, segments[0].TangentAtStart, true, halfWidth, debugLines);
            endCuts[n - 1] = EndCap(segments[n - 1].PointAtEnd, segments[n - 1].TangentAtEnd, false, halfWidth, debugLines);
        }

        Polyline current = null;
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
            cumulative += segments[i].GetLength();

            List<Point3d> pts = BuildSegmentZigZag(segments[i], width, step, phase, startCuts[i], endCuts[i]);
            if (pts.Count < 2)
            {
                current = null;
                continue;
            }

            if (current == null || !mitered[i])
            {
                current = new Polyline();
                result.Add(current);
            }
            Append(current, pts, tol);
        }

        // Closed path with a mitered first corner: the last zig-zag runs on into the first one.
        if (closed && mitered[0] && result.Count > 0)
        {
            Polyline first = result[0];
            Polyline last = result[result.Count - 1];
            if (ReferenceEquals(first, last))
            {
                if (first.Count > 2 && first[0].DistanceTo(first[first.Count - 1]) > tol)
                    first.Add(first[0]);
            }
            else
            {
                Append(last, first, tol);
                result.RemoveAt(0);
            }
        }

        return result.Where(pl => pl.Count >= 2).ToList();
    }


    // Edge alignment: one zig-zag on each side of the curve; the user clicks the side, with a live preview.
    static List<Polyline> PickSide(RhinoDoc doc, Curve path, double width, double angleDeg, CornerMode cornerMode,
                                   bool continuousRhythm, List<Line> debugLines)
    {
        double tol = doc.ModelAbsoluteTolerance;
        var offsets = new Dictionary<int, Curve>();
        var patterns = new Dictionary<int, List<Polyline>>();
        foreach (int side in new[] { 1, -1 })
        {
            Curve offset = OffsetToSide(path, 0.5 * width, side, tol);
            if (offset == null)
                continue;
            List<Polyline> pls = BuildPattern(offset, width, angleDeg, cornerMode, continuousRhythm);
            if (pls.Count > 0)
            {
                offsets[side] = offset;
                patterns[side] = pls;
            }
        }
        if (patterns.Count == 0)
        {
            RhinoApp.WriteLine("HardInsulationLine: the curve could not be offset by half the width.");
            return null;
        }

        var color = System.Drawing.Color.FromArgb(255, 47, 111, 220);
        var gp = new GetPoint();
        gp.SetCommandPrompt("Click the side of the curve the insulation goes to");
        gp.DynamicDraw += (sender, e) =>
        {
            if (patterns.TryGetValue(SideOfCurve(path, e.CurrentPoint), out List<Polyline> pls))
                foreach (Polyline pl in pls)
                    e.Display.DrawPolyline(pl, color, 2);
        };
        if (gp.Get() != GetResult.Point)
            return null;

        int picked = SideOfCurve(path, gp.Point());
        if (!offsets.TryGetValue(picked, out Curve pickedOffset))
        {
            RhinoApp.WriteLine("HardInsulationLine: the curve could not be offset to this side.");
            return null;
        }

        if (debugLines == null)
            return patterns[picked];

        // Build the picked side again, this time collecting the cut lines; the band centre line is shown too.
        foreach (Curve seg in GetSegments(pickedOffset, tol))
            debugLines.Add(new Line(seg.PointAtStart, seg.PointAtEnd));
        return BuildPattern(pickedOffset, width, angleDeg, cornerMode, continuousRhythm, debugLines);
    }


    public static void Run(RhinoDoc doc)
    {
        LoadConfig();

        string debugLayerName = LayerName + "_debug";
        ClearLayer(doc, debugLayerName);

        Curve path = GetPathCurve();
        if (path == null)
        {
            RhinoApp.WriteLine("Cancelled.");
            return;
        }

        if (!GetSettings(out double width, out double angleDeg, out CornerMode cornerMode,
                         out bool continuousRhythm, out bool alignEdge, out bool debugDraw))
        {
            RhinoApp.WriteLine("Cancelled.");
            return;
        }

        List<Line> debugLines = debugDraw ? new List<Line>() : null;
        if (debugDraw)
            RhinoApp.WriteLine(string.Format(
                "HardInsulationLine debug: width={0}, angle={1} deg, stroke step={2:0.####}, corner={3}, align={4}",
                width, angleDeg, width / Math.Tan(RhinoMath.ToRadians(angleDeg)), cornerMode,
                alignEdge ? "edge" : "center"));

        List<Polyline> zigzags = alignEdge
            ? PickSide(doc, path, width, angleDeg, cornerMode, continuousRhythm, debugLines)
            : BuildPattern(path, width, angleDeg, cornerMode, continuousRhythm, debugLines);
        if (zigzags == null)
        {
            RhinoApp.WriteLine("Cancelled.");
            return;
        }
        if (zigzags.Count == 0)
        {
            RhinoApp.WriteLine("HardInsulationLine: could not build the zig-zag.");
            return;
        }

        uint undoRecord = doc.BeginUndoRecord("Hard insulation line");
        try
        {
            int layerIndex = EnsureLayer(doc, LayerName, System.Drawing.Color.FromArgb(255, 120, 170, 255));
            var attrs = new ObjectAttributes { LayerIndex = layerIndex };

            var objIds = zigzags.Select(pl => doc.Objects.AddPolyline(pl, attrs)).ToList();

            if (objIds.Count > 1)
            {
                int groupIndex = doc.Groups.Add();
                foreach (Guid objId in objIds)
                    doc.Groups.AddToGroup(groupIndex, objId);
            }

            if (debugLines != null && debugLines.Count > 0)
            {
                int debugLayer = EnsureLayer(doc, debugLayerName, System.Drawing.Color.FromArgb(255, 255, 80, 80));
                var debugAttrs = new ObjectAttributes { LayerIndex = debugLayer };
                foreach (Line line in debugLines)
                    doc.Objects.AddLine(line, debugAttrs);
            }
        }
        finally
        {
            if (undoRecord != 0)
                doc.EndUndoRecord(undoRecord);
        }

        doc.Views.Redraw();

        RhinoApp.WriteLine("HardInsulationLine: {0} zig-zag(s) ({1:0.#} deg) added on layer '{2}'.", zigzags.Count, angleDeg, LayerName);
    }
}
