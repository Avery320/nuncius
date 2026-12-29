using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace Torquetum.Nuncius;

/// <summary>Converts Rhino objects and Grasshopper trees to and from the Tor API geometry contract.</summary>
internal static class GeometryCollectionConverter
{
    private const double ParameterTolerance = 1e-10;
    private const string PeriodicSeamKey = "Torquetum.PeriodicSeam";
    private const double DefaultCurveToleranceMetres = 0.0001;

    // Deferred STEP exports retain the destination slot and the source branch, item and member path.
    private sealed record StepItem(GeometryBase Shape, Transform? Placement,
        object?[] Slots, int Slot, int[] Path, int SourceIndex, string? MemberField);

    // Both directions use the document scale. The Collection itself always uses metres.
    internal static double MetresPerUnit(UnitSystem? units)
    {
        if (units is null or UnitSystem.None or UnitSystem.Unset or UnitSystem.CustomUnits)
            throw CollectionFormatException.At("UNIT_UNAVAILABLE",
                "Set a supported model unit in the Rhino document, such as Millimeters or Meters.");
        var scale = RhinoMath.UnitScale(units.Value, UnitSystem.Meters);
        return scale > 0 && double.IsFinite(scale)
            ? scale
            : throw CollectionFormatException.At("UNIT_UNAVAILABLE", "Cannot convert this Rhino document unit.");
    }

    internal static GeometryCollection? Build(
        GH_Structure<IGH_Goo> geometry, double scale,
        List<CollectionDiagnostic> diagnostics, RhinoDoc? document)
    {
        var branches = new List<(int[] Path, object?[] Slots)>(geometry.PathCount);
        var cad = new List<StepItem>();
        var version = "0.0";
        HashSet<Guid>? activeBlocks = null;
        for (var branchIndex = 0; branchIndex < geometry.PathCount; branchIndex++)
        {
            var path = geometry.Paths[branchIndex].Indices.ToArray();
            var values = geometry.Branches[branchIndex];
            var slots = new object?[values.Count];
            for (var index = 0; index < slots.Length; index++)
            {
                var item = values[index];
                if (item == null) continue;
                try
                {
                    Prepare(SourceGeometry(item), item.TypeName, null, slots, index, path, index);
                }
                catch (CollectionFormatException error)
                {
                    diagnostics.Add(error.Diagnostic with { Path = path, ItemIndex = index });
                }
            }
            branches.Add((path, slots));
        }
        if (diagnostics.Count != 0)
            return null;

        // Export CAD only after the rest of the tree has passed conversion.
        double? toleranceMetres = null;
        foreach (var (shape, placement, slots, slot, path, index, memberField) in cad)
        {
            try
            {
                var shapes = RhinoStepGeometry.Encode(shape, placement, scale,
                    toleranceMetres ??= RhinoStepGeometry.ToleranceMetres(document));
                slots[slot] = shapes.Select(part => new { kind = "brep-step", shapeType = part.ShapeType, step = part.Text }).ToArray();
            }
            catch (CollectionFormatException error)
            {
                diagnostics.Add(error.Diagnostic.Within(memberField) with { Path = path, ItemIndex = index });
                return null;
            }
        }

        try
        {
            return GeometryCollection.FromUtf8(GeometryCollection.Snapshot(branches.Select(branch => new
            {
                path = branch.Path,
                items = Flatten(branch.Slots),
            }), version));
        }
        catch (CollectionFormatException error)
        {
            var diagnostic = error.Diagnostic;
            if (diagnostic is { Path: { } path, ItemIndex: int index } &&
                branches.Find(branch => branch.Path.AsSpan().SequenceEqual(path)).Slots is { } slots)
            {
                // An expanded block, point cloud or BRep can occupy several wire slots.
                var sources = slots.SelectMany((slot, source) => Enumerable.Repeat(source,
                    slot is object?[] group ? Flatten(group).Count() : 1));
                diagnostic = diagnostic with { ItemIndex = sources.ElementAt(index) };
            }
            diagnostics.Add(diagnostic);
            return null;
        }

        // Branch items and group members use the same converters.
        // The destination can be inside a group while the source branch and item index stay fixed.
        void Prepare(object? value, string? typeName, Transform? placement,
            object?[] slots, int slot, int[] path, int index, int depth = 0, string? memberField = null)
        {
            switch (value)
            {
                case GH_GeometryGroup group:
                {
                    GeometryCollection.CheckGroupDepth(depth);
                    var contents = new object?[group.Objects.Count];
                    if (contents.Length == 0)
                        throw CollectionFormatException.At("INVALID_GEOMETRY", "A group requires at least one geometry member.", "members");
                    // Deferred exports carry the full member path. Immediate failures add one segment as they unwind.
                    for (var child = 0; child < contents.Length; child++)
                    {
                        var field = $"members/{child}";
                        try
                        {
                            var member = group.Objects[child] ?? throw CollectionFormatException.At(
                                "INVALID_GEOMETRY", "A group member must be geometry.");
                            Prepare(SourceGeometry(member), member.TypeName, placement, contents, child, path, index,
                                depth + 1, memberField == null ? field : $"{memberField}/{field}");
                        }
                        catch (CollectionFormatException error)
                        {
                            throw new CollectionFormatException(error.Diagnostic.Within(field));
                        }
                    }
                    // Enumerate members during serialization, after deferred STEP exports fill their slots.
                    slots[slot] = new { kind = "group", members = Flatten(contents) };
                    return;
                }
                case InstanceReferenceGeometry instance:
                {
                    var id = instance.ParentIdefId;
                    var definition = document?.InstanceDefinitions.Find(id, true)
                        ?? throw CollectionFormatException.At("BLOCK_DEFINITION_MISSING", "The block definition is unavailable in this Rhino document.");
                    var blocks = activeBlocks ??= new HashSet<Guid>();
                    if (!blocks.Add(id))
                        throw CollectionFormatException.At("RECURSIVE_BLOCK", "The block definition contains a recursive reference.");
                    try
                    {
                        var members = definition.GetObjects();
                        if (members is not { Length: > 0 })
                            throw CollectionFormatException.At("EMPTY_BLOCK", "The block definition contains no geometry.");
                        // Apply each nested instance transform in its parent's coordinate space.
                        var world = placement is { } parent ? parent * instance.Xform : instance.Xform;
                        if (!world.IsAffine || !world.TryGetInverse(out _))
                            throw CollectionFormatException.At("INVALID_BLOCK_TRANSFORM", "The block placement must be affine and invertible.");
                        Transform? memberPlacement = world.IsIdentity ? null : world;
                        var contents = new object?[members.Length];
                        for (var child = 0; child < contents.Length; child++)
                            Prepare(members[child].Geometry, "block member", memberPlacement, contents, child, path, index, depth, memberField);
                        slots[slot] = contents;
                        return;
                    }
                    finally { blocks.Remove(id); }
                }
                case PointCloud cloud:
                {
                    var points = cloud.GetPoints();
                    if (points is not { Length: > 0 })
                        throw CollectionFormatException.At("EMPTY_POINT_CLOUD", "The point cloud contains no points.");
                    slots[slot] = points.Select(point =>
                        EncodePoint(placement is { } pointPlacement ? pointPlacement * point : point, scale)).ToArray();
                    return;
                }
                case Brep or Surface or SubD:
                    cad.Add(new((GeometryBase)value, placement, slots, slot, path, index, memberField));
                    return;
            }

            using var placed = placement is { } transform && value is GeometryBase native
                ? native is ArcCurve arc && transform.SimilarityType == TransformSimilarityType.NotSimilarity
                    ? arc.ToNurbsCurve() : native.Duplicate()
                : null;
            if (placement is { } position && (placed == null || !placed.Transform(position) || !placed.IsValid))
                throw CollectionFormatException.At("INVALID_BLOCK_TRANSFORM", "Rhino could not place a block member.");
            slots[slot] = EncodeItem(placed ?? value, typeName, scale, document, ref version);
        }
    }

    private static object? SourceGeometry(IGH_Goo item)
    {
        // Preserve native groups here, including groups wrapped in a generic parameter.
        // ScriptVariable exposes a group's members as a list and drops the group wrapper.
        var value = item switch
        {
            GH_GeometryGroup => item,
            GH_ObjectWrapper wrapper => wrapper.Value,
            _ => item.ScriptVariable(),
        };
        if (value is IGH_Goo wrapped && value is not GH_GeometryGroup)
            value = wrapped.ScriptVariable();
        return value is RhinoObject reference ? reference.Geometry : value;
    }

    // Expand arrays from blocks, point clouds and split BReps into the surrounding list.
    // Group objects and null slots each occupy one entry.
    private static IEnumerable<object?> Flatten(object?[] slots)
    {
        foreach (var slot in slots)
        {
            if (slot is object?[] group)
                foreach (var item in Flatten(group)) yield return item;
            else
                yield return slot;
        }
    }

    internal static GH_Structure<IGH_Goo>? Unpack(
        GeometryCollection collection, double scale, List<CollectionDiagnostic> diagnostics, RhinoDoc? document)
    {
        var geometry = new GH_Structure<IGH_Goo>();
        double? toleranceMetres = null;
        foreach (var branch in collection.Payload.GetProperty("branches").EnumerateArray())
        {
            var indices = branch.GetProperty("path").EnumerateArray().Select(value => (int)value.GetDouble()).ToArray();
            var path = new GH_Path(indices);
            geometry.EnsurePath(path);
            var index = 0;
            foreach (var item in branch.GetProperty("items").EnumerateArray())
            {
                try
                {
                    geometry.Append(item.ValueKind == JsonValueKind.Null
                        ? null!
                        : DecodeItem(item, scale, document, ref toleranceMetres), path);
                }
                catch (CollectionFormatException error)
                {
                    diagnostics.Add(error.Diagnostic with { Path = indices, ItemIndex = index });
                }
                index++;
            }
        }
        if (diagnostics.Count == 0)
            return geometry;

        // The conversion is atomic. Release native objects from the discarded result.
        foreach (var branch in geometry.Branches)
        foreach (var item in branch)
            DisposeGeometry(item);
        return null;
    }

    // Walk decoded groups to release the native geometry created for their members.
    private static void DisposeGeometry(IGH_Goo? item)
    {
        switch (item)
        {
            case GH_GeometryGroup group:
                foreach (var member in group.Objects) DisposeGeometry(member);
                break;
            case GH_Curve curve: curve.Value.Dispose(); break;
            case GH_Mesh mesh: mesh.Value.Dispose(); break;
            case GH_Brep brep: brep.Value.Dispose(); break;
        }
    }

    private static object EncodeItem(object? native, string? typeName, double scale, RhinoDoc? document, ref string version)
    {
        object EncodeLine(Point3d from, Point3d to, Interval? domain = null) => new
        {
            kind = "line", start = Point(from, scale), end = Point(to, scale),
            domain = domain.HasValue ? Interval(domain.Value, 1) : null,
        };
        using var curveValue = native switch
        {
            Arc arc when arc.IsValid => new ArcCurve(arc),
            Circle circle when circle.IsValid => new ArcCurve(circle),
            Ellipse ellipse when ellipse.IsValid => ellipse.ToNurbsCurve(),
            _ => (Curve?)null,
        };
        return (curveValue ?? native) switch
        {
            Point3d point => EncodePoint(point, scale),
            Rhino.Geometry.Point point => EncodePoint(point.Location, scale),
            Line line => EncodeLine(line.From, line.To),
            LineCurve line => EncodeLine(line.PointAtStart, line.PointAtEnd, line.Domain),
            Curve curve => EncodeCurve(curve, scale, document, ref version),
            Polyline polyline => EncodePolyline(polyline, scale),
            Rectangle3d rectangle when rectangle.IsValid => EncodePolyline(rectangle.ToPolyline(), scale),
            Plane plane => EncodeFrame(plane, scale, "plane"),
            Box box => new
            {
                kind = "box", plane = EncodeFrame(box.Plane, scale),
                x = Interval(box.X, scale), y = Interval(box.Y, scale), z = Interval(box.Z, scale),
            },
            Mesh mesh => EncodeMesh(mesh, scale, ref version),
            Arc or Circle or Ellipse or Rectangle3d =>
                throw CollectionFormatException.At("INVALID_GEOMETRY", "Rhino could not construct a valid curve."),
            _ => throw CollectionFormatException.At("UNSUPPORTED_GEOMETRY",
                $"This collection version cannot represent {native?.GetType().Name ?? typeName}.", "kind"),
        };
    }

    private static object EncodePoint(Point3d point, double scale) => new { kind = "point", position = Point(point, scale) };

    private static object EncodeFrame(Plane plane, double scale, string? kind = null) => new
    {
        kind, origin = Point(plane.Origin, scale), normal = Vector(plane.ZAxis), direction = Vector(plane.XAxis),
    };

    private static object EncodeCurve(Curve curve, double scale, RhinoDoc? document, ref string version)
    {
        if (!curve.IsValid)
            throw CollectionFormatException.At("INVALID_GEOMETRY", "Rhino could not read a valid curve.");
        var closed = curve.IsClosed;
        if (curve is ArcCurve circular)
        {
            version = "0.1";
            var arc = circular.Arc;
            var radial = circular.PointAtStart - arc.Center;
            var plane = EncodeFrame(new Plane(arc.Center, radial, circular.TangentAtStart), scale);
            var radius = Scale(arc.Radius, scale);
            var domain = Interval(curve.Domain, 1);
            return closed ? new { kind = "circle", plane, radius, domain }
                : new { kind = "arc", plane, radius, sweep = arc.Angle, domain };
        }
        if (curve is NurbsCurve spline)
        {
            version = "0.1";
            return EncodeSpline(spline, scale);
        }
        if (HasLinearSpans(curve) && curve.TryGetPolyline(out var points, out var parameters)
            && points.Count >= 2 && closed == IsClosed(points))
        {
            var domain = curve.Domain;
            var keepDomain = parameters.Length == points.Count && IsUniform(parameters, domain);
            return EncodePolyline(points, scale, closed, keepDomain ? domain : null);
        }

        // Sample curved spans in Rhino model units before scaling the vertices to metres.
        var tolerance = document?.ModelAbsoluteTolerance ?? 0;
        if (!double.IsFinite(tolerance) || tolerance <= 0)
            tolerance = DefaultCurveToleranceMetres / scale;
        var angle = document?.ModelAngleToleranceRadians ?? 0;
        if (!double.IsFinite(angle) || angle <= 0)
            angle = Math.PI / 180;
        using var approximation = curve.ToPolyline(tolerance, angle, 0, 0);
        if (approximation == null || !approximation.TryGetPolyline(out points)
            || points.Count < (closed ? 4 : 2)
            || (closed ? points.First.DistanceTo(points.Last) > tolerance : IsClosed(points)))
            throw CollectionFormatException.At("CURVE_CONVERSION_FAILED", "Rhino could not approximate the curve while preserving closure.");
        return EncodePolyline(points, scale, closed);
    }

    private static object EncodeSpline(NurbsCurve curve, double scale)
    {
        var degree = curve.Degree;
        var poles = curve.Points;
        var knots = new double[curve.Knots.Count + 2];
        for (var i = 0; i < curve.Knots.Count; i++) knots[i + 1] = curve.Knots[i];
        knots[0] = curve.Knots.SuperfluousKnot(true);
        knots[^1] = curve.Knots.SuperfluousKnot(false);
        var wrap = PeriodicWrap(curve);
        var periodic = wrap > 0;
        var count = poles.Count - wrap;
        if (periodic)
        {
            var seam = knots[degree];
            var period = knots[knots.Length - degree - 1] - seam;
            knots[0] = knots[count] - period;
            knots[^1] = knots[knots.Length - 1 - count] + period;
        }
        var points = new double[count][];
        var weights = new double[count];
        for (var i = 0; i < count; i++)
        {
            var pole = poles[i];
            points[i] = Point(pole.Location, scale);
            weights[i] = pole.Weight;
        }
        return new { kind = "nurbs", points, weights, knots, degree, periodic, domain = Interval(curve.Domain, 1) };
    }

    // OpenNURBS recognizes degree repeated poles. A multiple seam needs fewer repeated
    // poles to keep both end spans nonempty. Verify the cyclic knots and poles in that case.
    private static int PeriodicWrap(NurbsCurve curve, bool declaredPeriodic = false)
    {
        int degree = curve.Degree, total = curve.Points.Count;
        if (curve.IsPeriodic) return degree;
        if (!curve.IsClosed || !(declaredPeriodic || curve.UserDictionary.GetBool(PeriodicSeamKey, false))) return 0;
        var knots = curve.Knots;
        int multiplicity = knots.KnotMultiplicity(degree - 1), wrap = degree + 1 - multiplicity;
        if (wrap <= 0 || (multiplicity == 1 && degree > 1) || knots.KnotMultiplicity(total - 1) != multiplicity) return 0;
        var count = total - wrap;
        for (var i = 0; i < wrap; i++)
            if (!curve.Points[i].Equals(curve.Points[count + i])) return 0;
        var period = curve.Domain.Length;
        for (var i = 0; i + count < knots.Count; i++)
            if (Math.Abs((knots[i + count] - knots[i]) - period) > ParameterTolerance * period) return 0;
        return wrap;
    }

    private static bool HasLinearSpans(Curve curve)
    {
        if (curve is not PolyCurve composite)
            return curve is LineCurve or PolylineCurve or NurbsCurve { Degree: 1, IsRational: false };

        // Rhino extracts the vertices. Check the segments first because extraction can merge their endpoints.
        var count = composite.SegmentCount;
        Point3d end = default;
        for (var index = 0; index < count; index++)
        {
            using var segment = composite.SegmentCurve(index);
            if (segment == null || !HasLinearSpans(segment) || (index > 0 && segment.PointAtStart != end))
                return false;
            end = segment.PointAtEnd;
        }
        return count > 0 && (!composite.IsClosed || composite.PointAtStart == end);
    }

    private static object EncodePolyline(Polyline line, double scale, bool? isClosed = null, Interval? domain = null)
    {
        var closed = isClosed ?? IsClosed(line);
        var points = line.Take(line.Count - (closed ? 1 : 0)).Select(point => Point(point, scale)).ToArray();
        return new { kind = "polyline", points, closed, domain = domain.HasValue ? Interval(domain.Value, 1) : null };
    }

    private static bool IsClosed(Polyline points) => points.Count > 2 && points.First == points.Last;

    private static bool IsUniform(double[] parameters, Interval domain)
    {
        var length = domain.Length;
        if (parameters.Length < 2 || !double.IsFinite(length) || length <= 0)
            return false;
        for (var i = 0; i < parameters.Length; i++)
        {
            var offset = (parameters[i] - domain.T0) / length;
            if (!double.IsFinite(offset) || Math.Abs(offset - (double)i / (parameters.Length - 1)) > ParameterTolerance)
                return false;
        }
        return true;
    }

    // Rhino stores sRGB bytes. The geometry buffer and wire format use linear-light floats.
    private static double LinearChannel(byte value)
    {
        var s = value / 255d;
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    private static int SrgbByte(double linear) => (int)Math.Round(255 * (linear <= 0.0031308
        ? 12.92 * linear : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055));

    private static object EncodeMesh(Mesh mesh, double scale, ref string version)
    {
        var positions = Enumerable.Range(0, mesh.Vertices.Count).Select(i => Point(mesh.Vertices.Point3dAt(i), scale)).ToArray();
        var faces = mesh.Faces.Select(f => f.IsQuad ? new[] { f.A, f.B, f.C, f.D } : new[] { f.A, f.B, f.C }).ToArray();
        if (mesh.Faces.QuadCount == 0 && mesh.Normals.Count == 0 && mesh.VertexColors.Count == 0)
            return new { kind = "triangle-mesh", positions, triangles = faces };

        version = "0.1";
        return new
        {
            kind = "mesh", positions, faces,
            normals = mesh.Normals.Count == 0 ? null : mesh.Normals.Select(n => Vector(n)).ToArray(),
            colors = mesh.VertexColors.Count == 0 ? null : mesh.VertexColors
                .Select(c => new[] { LinearChannel(c.R), LinearChannel(c.G), LinearChannel(c.B), c.A / 255d }).ToArray(),
        };
    }

    private static IGH_GeometricGoo DecodeItem(JsonElement item, double scale, RhinoDoc? document, ref double? toleranceMetres)
    {
        Point3d Position(string field) => Point(item.GetProperty(field), scale);
        Interval Section(string field) => Interval(item.GetProperty(field), scale);
        return item.GetProperty("kind").GetString() switch
        {
            "point" => new GH_Point(Position("position")),
            "line" => DecodeLine(new Line(Position("start"), Position("end")), item),
            "polyline" => DecodePolyline(item, scale),
            "circle" or "arc" => DecodeCircularCurve(item, scale),
            "nurbs" => DecodeSpline(item, scale),
            "plane" => new GH_Plane(ReadPlane(item, scale)),
            "box" => new GH_Box(new Box(ReadPlane(item.GetProperty("plane"), scale), Section("x"), Section("y"), Section("z"))),
            "triangle-mesh" or "mesh" => DecodeMesh(item, scale),
            "group" => DecodeGroup(item, scale, document, ref toleranceMetres),
            "brep-step" => new GH_Brep(RhinoStepGeometry.Decode(item.GetProperty("shapeType").GetString()!,
                item.GetProperty("step").GetString()!, scale, toleranceMetres ??= RhinoStepGeometry.ToleranceMetres(document))),
            _ => throw CollectionFormatException.At("UNSUPPORTED_GEOMETRY", "This collection version cannot be unpacked."),
        };
    }

    private static GH_Curve DecodeCircularCurve(JsonElement item, double scale)
    {
        var plane = ReadPlane(item.GetProperty("plane"), scale);
        var radius = Scale(item.GetProperty("radius").GetDouble(), scale);
        var curve = item.TryGetProperty("sweep", out var sweep)
            ? new ArcCurve(new Arc(plane, radius, sweep.GetDouble())) : new ArcCurve(new Circle(plane, radius));
        return FinishCurve(curve, item);
    }

    private static GH_Curve DecodeSpline(JsonElement item, double scale)
    {
        var points = item.GetProperty("points").EnumerateArray().Select(p => Point(p, scale)).ToArray();
        var weights = item.GetProperty("weights").EnumerateArray().Select(w => w.GetDouble()).ToArray();
        var knots = item.GetProperty("knots");
        var degree = (int)item.GetProperty("degree").GetDouble();
        var curve = new NurbsCurve(3, weights.Any(w => w != 1), degree + 1, knots.GetArrayLength() - degree - 1);
        for (var i = 0; i < curve.Points.Count; i++)
            curve.Points.SetPoint(i, points[i % points.Length], weights[i % points.Length]);
        for (var i = 0; i < curve.Knots.Count; i++) curve.Knots[i] = knots[i + 1].GetDouble();
        // A C0 periodic seam and a closed clamped curve can share the same Rhino knot list.
        if (item.GetProperty("periodic").GetBoolean() && !curve.IsPeriodic && PeriodicWrap(curve, true) > 0)
            curve.UserDictionary.Set(PeriodicSeamKey, true);
        return FinishCurve(curve, item);
    }

    private static GH_Curve FinishCurve(Curve curve, JsonElement item)
    {
        var domain = Interval(item.GetProperty("domain"), 1);
        curve.Domain = domain;
        if (curve.IsValid && curve.Domain == domain &&
            (!item.TryGetProperty("periodic", out var periodic) || (PeriodicWrap((NurbsCurve)curve) > 0) == periodic.GetBoolean()))
            return new GH_Curve(curve);
        curve.Dispose();
        throw CollectionFormatException.At("INVALID_GEOMETRY", "Rhino could not reconstruct the curve and its parameter domain.");
    }

    // Recreate the native Group so Grasshopper's Ungroup can recover its ordered direct members.
    private static GH_GeometryGroup DecodeGroup(JsonElement item, double scale, RhinoDoc? document, ref double? toleranceMetres)
    {
        var group = new GH_GeometryGroup();
        try
        {
            // Members use the same document scale and cached STEP tolerance as the surrounding tree.
            foreach (var member in item.GetProperty("members").EnumerateArray())
                group.Objects.Add(DecodeItem(member, scale, document, ref toleranceMetres));
            return group;
        }
        catch (Exception error)
        {
            // The decoder still owns the partial group. Its member count gives the failing index.
            DisposeGeometry(group);
            if (error is CollectionFormatException conversion)
                throw new CollectionFormatException(conversion.Diagnostic.Within($"members/{group.Objects.Count}"));
            throw;
        }
    }

    private static IGH_GeometricGoo DecodeLine(Line line, JsonElement item)
    {
        if (line.From == line.To)
            throw CollectionFormatException.At("PRECISION_LOSS", "Unit conversion made the line's endpoints coincide.");
        var interval = ReadDomain(item, new Interval(0, 1));
        if (interval.T0 == 0 && interval.T1 == 1)
            return new GH_Line(line);
        var curve = new LineCurve(line, interval.T0, interval.T1);
        if (curve.IsValid && curve.Domain == interval)
            return new GH_Curve(curve);
        curve.Dispose();
        throw CollectionFormatException.At("PARAMETERIZATION_UNSUPPORTED",
            "Rhino could not reconstruct the line's original domain.", "domain");
    }

    private static GH_Curve DecodePolyline(JsonElement item, double scale)
    {
        var points = item.GetProperty("points").EnumerateArray().Select(point => Point(point, scale)).ToList();
        var closed = item.GetProperty("closed").GetBoolean();
        // Rhino represents closure with a repeated endpoint.
        if (closed)
            points.Add(points[0]);
        var curve = new PolylineCurve(points);
        try
        {
            var interval = ReadDomain(item, new Interval(0, points.Count - 1));
            curve.Domain = interval;
            if (curve.Domain != interval || curve.IsClosed != closed
                || !curve.TryGetPolyline(out var reconstructed, out var parameters)
                || !points.SequenceEqual(reconstructed) || !IsUniform(parameters, interval))
                throw CollectionFormatException.At("PARAMETERIZATION_UNSUPPORTED",
                    "Rhino could not reconstruct this polyline with the same vertices and domain.");
            return new GH_Curve(curve);
        }
        catch
        {
            curve.Dispose();
            throw;
        }
    }

    private static Plane ReadPlane(JsonElement item, double scale)
    {
        // Rebuild a right-handed frame from the wire normal and X-axis direction.
        var normal = Vector(item.GetProperty("normal"));
        normal.Unitize();
        var y = Vector3d.CrossProduct(normal, Vector(item.GetProperty("direction")));
        var x = Vector3d.CrossProduct(y, normal);
        var plane = new Plane(Point(item.GetProperty("origin"), scale), x, y);
        return plane.IsValid ? plane : throw CollectionFormatException.At("INVALID_GEOMETRY", "Rhino rejected the plane.");
    }

    private static GH_Mesh DecodeMesh(JsonElement item, double scale)
    {
        var result = new Mesh();
        try
        {
            // Check coordinates after insertion because Rhino can store mesh vertices as floats.
            result.Vertices.UseDoublePrecisionVertices = true;
            foreach (var value in item.GetProperty("positions").EnumerateArray())
            {
                var point = Point(value, scale);
                var index = result.Vertices.Add(point);
                if (index < 0 || result.Vertices.Point3dAt(index) != point)
                    throw CollectionFormatException.At("PRECISION_LOSS", "Rhino could not retain the mesh vertex in double precision.");
            }
            foreach (var f in (item.TryGetProperty("faces", out var faces) ? faces : item.GetProperty("triangles")).EnumerateArray())
            {
                int a = (int)f[0].GetDouble(), b = (int)f[1].GetDouble(), c = (int)f[2].GetDouble();
                if (f.GetArrayLength() == 4) result.Faces.AddFace(a, b, c, (int)f[3].GetDouble());
                else result.Faces.AddFace(a, b, c);
            }
            if (item.TryGetProperty("normals", out var normals))
                foreach (var n in normals.EnumerateArray())
                    result.Normals.Add(n[0].GetSingle(), n[1].GetSingle(), n[2].GetSingle());
            if (item.TryGetProperty("colors", out var colors))
                foreach (var color in colors.EnumerateArray())
                {
                    result.VertexColors.Add(System.Drawing.Color.FromArgb((int)Math.Round(color[3].GetDouble() * 255),
                        SrgbByte(color[0].GetDouble()), SrgbByte(color[1].GetDouble()), SrgbByte(color[2].GetDouble())));
                }
            if (!result.IsValid)
                throw CollectionFormatException.At("INVALID_GEOMETRY", "Rhino could not reconstruct a valid mesh.");
            return new GH_Mesh(result);
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static double[] Point(Point3d value, double scale) =>
        value.IsValid ? new[] { Scale(value.X, scale), Scale(value.Y, scale), Scale(value.Z, scale) }
            : throw CollectionFormatException.At("INVALID_GEOMETRY", "The Rhino point is unset or nonfinite.");

    private static double[] Vector(Vector3d value) => new[] { Scale(value.X, 1), Scale(value.Y, 1), Scale(value.Z, 1) };
    private static double[] Interval(Interval value, double scale) => new[] { Scale(value.T0, scale), Scale(value.T1, scale) };
    private static Point3d Point(JsonElement value, double scale)
    {
        var point = new Point3d(Scale(value[0].GetDouble(), scale), Scale(value[1].GetDouble(), scale), Scale(value[2].GetDouble(), scale));
        return point.IsValid ? point : throw CollectionFormatException.At("PRECISION_LOSS", "The target Rhino coordinates are invalid.");
    }
    private static Vector3d Vector(JsonElement value) => new(value[0].GetDouble(), value[1].GetDouble(), value[2].GetDouble());
    // Curve parameters are independent of the document's length unit.
    private static Interval ReadDomain(JsonElement value, Interval fallback) =>
        value.TryGetProperty("domain", out var domain) ? Interval(domain, 1) : fallback;

    private static Interval Interval(JsonElement value, double scale)
    {
        var a = Scale(value[0].GetDouble(), scale);
        var b = Scale(value[1].GetDouble(), scale);
        return a < b ? new Interval(a, b) : throw CollectionFormatException.At("PRECISION_LOSS", "The target interval collapsed.");
    }
    private static double Scale(double value, double scale)
    {
        var result = value * scale;
        return double.IsFinite(result) && (value == 0 || result != 0)
            ? result : throw CollectionFormatException.At("PRECISION_LOSS", "The value is outside the supported numeric range.");
    }
}
