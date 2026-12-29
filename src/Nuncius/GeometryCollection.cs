using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rhino.Geometry;

namespace Torquetum.Nuncius;

/// <summary>Locates a local conversion failure or a Tor API rejection within a geometry tree.</summary>
internal sealed record CollectionDiagnostic(string? Code, string? Message, int[]? Path = null,
    int? ItemIndex = null, string? Field = null, string? Reason = null)
{
    // Prefix the field with the member path while keeping the outer branch and item index.
    internal CollectionDiagnostic Within(string? prefix) => prefix == null ? this : this with
    {
        Field = Field == null ? prefix : $"{prefix}/{Field}",
    };

    public override string ToString() => Describe($"{Code}: {Message}");

    internal string Describe(string message) =>
        (Path is { Length: > 0 } path ? $"Branch {{{string.Join(";", path)}}}: " : "")
        + (ItemIndex is { } index ? $"Item {index}: " : "") + message
        + (string.IsNullOrWhiteSpace(Field) ? "" : $" ({Field})")
        + (string.IsNullOrWhiteSpace(Reason) ? "" : $" [{Reason}]");
}

internal sealed class CollectionFormatException : FormatException
{
    internal CollectionFormatException(CollectionDiagnostic diagnostic) => Diagnostic = diagnostic;

    internal CollectionDiagnostic Diagnostic { get; }
    public override string Message => Diagnostic.ToString();

    internal static CollectionFormatException At(string code, string message, string? field = null) =>
        new(new CollectionDiagnostic(code, message, Field: field));
}

/// <summary>An immutable geometry tree in Project coordinates and metres.</summary>
public sealed class GeometryCollection
{
    internal const int MaxExchangeBytes = 32 * 1024 * 1024;
    private const double MinimumPlaneAxis = 1e-9;
    private static readonly JsonSerializerOptions SnapshotOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly JsonElement Contract = ReadContract();
    // Read the same nesting limit that Torquetum advertises through the API.
    private static readonly int MaxGroupDepth = Contract.GetProperty("x-tor-max-group-depth").GetInt32();
    private static readonly JsonElement CollectionProperties = Contract.GetProperty("properties");
    private static readonly JsonElement Definitions = Contract.GetProperty("$defs");
    private static readonly HashSet<string> LegacyKinds = Definitions.GetProperty("legacyGeometry").GetProperty("properties")
        .GetProperty("kind").GetProperty("enum").EnumerateArray().Select(v => v.GetString()!).ToHashSet(StringComparer.Ordinal);
    private static readonly ObjectFields CollectionFields = ObjectFields.Read(Contract);
    private static readonly ObjectFields BranchFields = ObjectFields.Read(CollectionProperties.GetProperty("branches").GetProperty("items"));
    private static readonly ObjectFields PlaneFields = ObjectFields.Read(Definitions.GetProperty("planeFrame"));
    private static readonly Dictionary<string, ObjectFields> GeometryFields = Definitions.GetProperty("geometry")
        .GetProperty("oneOf").EnumerateArray().ToDictionary(
            shape => shape.GetProperty("properties").GetProperty("kind").GetProperty("const").GetString()!,
            ObjectFields.Read, StringComparer.Ordinal);

    private GeometryCollection(ReadOnlyMemory<byte> utf8, JsonElement payload, int branchCount, int count, int geometryCount, HashSet<string> kinds)
    {
        Utf8 = utf8;
        Payload = payload;
        BranchCount = branchCount;
        SlotCount = count;
        GeometryCount = geometryCount;
        Kinds = kinds;
    }

    public JsonElement Payload { get; }
    internal ReadOnlyMemory<byte> Utf8 { get; }
    internal IReadOnlySet<string> Kinds { get; }
    public int BranchCount { get; }
    public int SlotCount { get; }
    public int GeometryCount { get; }

    public override string ToString() => $"{BranchCount} branches, {SlotCount} slots, {GeometryCount} geometries";

    internal static GeometryCollection FromUtf8(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length > MaxExchangeBytes)
            throw CollectionFormatException.At("CONTENT_TOO_LARGE", "The collection exceeds the transfer limit.");
        // Keep the same immutable bytes for HTTP and for the JSON document's backing memory.
        var payload = JsonDocument.Parse(utf8).RootElement;
        CollectionFields.Check(payload);
        var version = payload.GetProperty("schemaVersion").GetString()!;
        var kinds = new HashSet<string>(StringComparer.Ordinal);

        // Nulls count as slots. A group counts as one geometry in its branch, regardless of its member count.
        var source = payload.GetProperty("branches");
        var entries = Elements(source, "branches");
        var branches = new List<(int[] Path, JsonElement Value)>(source.GetArrayLength());
        var previousPath = Array.Empty<int>();
        var outOfOrder = false;
        var slots = 0;
        var geometryCount = 0;
        foreach (var branch in entries)
        {
            BranchFields.Check(branch);
            var path = Elements(branch.GetProperty("path"), "path", 1).Select(value => Integer(value, "path")).ToArray();
            var order = previousPath.AsSpan().SequenceCompareTo(path);
            if (order == 0)
                throw DuplicatePath(path);
            outOfOrder |= order > 0;
            branches.Add((path, branch));
            previousPath = path;
            var index = 0;
            foreach (var item in Elements(branch.GetProperty("items"), "items"))
            {
                if (item.ValueKind != JsonValueKind.Null)
                {
                    try
                    {
                        CheckItem(item, version, kinds);
                        geometryCount++;
                    }
                    catch (CollectionFormatException error)
                    {
                        throw new CollectionFormatException(error.Diagnostic with { Path = path, ItemIndex = index });
                    }
                }
                index++;
            }
            slots += index;
        }

        if (outOfOrder)
        {
            // Rebuild the UTF-8 snapshot only when the branch order needs normalization.
            branches.Sort((left, right) => left.Path.AsSpan().SequenceCompareTo(right.Path));
            for (var index = 1; index < branches.Count; index++)
                if (branches[index - 1].Path.AsSpan().SequenceEqual(branches[index].Path))
                    throw DuplicatePath(branches[index].Path);
            utf8 = Snapshot(branches.Select(branch => branch.Value), version);
            payload = JsonDocument.Parse(utf8).RootElement;
        }
        return new GeometryCollection(utf8, payload, branches.Count, slots, geometryCount, kinds);
    }

    private static CollectionFormatException DuplicatePath(int[] path) =>
        new(new("INVALID_COLLECTION", "Duplicate branch path.", path, Field: "path"));

    // The encoded snapshot can be shared by validation, sending and retries.
    internal static byte[] Snapshot<T>(IEnumerable<T> branches, string schemaVersion) => JsonSerializer.SerializeToUtf8Bytes(
        new { schemaVersion, units = "m", space = "project", branches }, SnapshotOptions);

    // The embedded schema governs fields. These checks enforce geometry invariants across fields.
    private static void CheckItem(JsonElement item, string version, HashSet<string> kinds, int depth = 0)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("kind", out var value))
            throw Invalid("Expected a geometry object with a kind.", "kind");
        var kind = Text(value, "kind");
        if (!GeometryFields.TryGetValue(kind, out var fields) || (version == "0.0" && !LegacyKinds.Contains(kind)))
            throw CollectionFormatException.At("UNSUPPORTED_GEOMETRY", "This geometry kind is unsupported.", "kind");
        fields.Check(item);
        kinds.Add(kind);
        switch (kind)
        {
            case "point":
                Coordinates(item.GetProperty("position"), "position");
                break;
            case "line":
                if (Coordinates(item.GetProperty("start"), "start") == Coordinates(item.GetProperty("end"), "end"))
                    throw Invalid("A line's endpoints must differ.", "end");
                break;
            case "polyline":
                CheckPolyline(item);
                break;
            case "plane":
                CheckPlane(item);
                break;
            case "circle":
            case "arc":
                var frame = item.GetProperty("plane");
                PlaneFields.Check(frame);
                CheckPlane(frame);
                if (Number(item.GetProperty("radius"), "radius") <= 0) throw Invalid("Expected a positive radius.", "radius");
                if (kind == "arc" && Number(item.GetProperty("sweep"), "sweep") is <= 0 or >= (2 * Math.PI))
                    throw Invalid("Expected an arc sweep between zero and one revolution.", "sweep");
                break;
            case "nurbs":
                CheckSpline(item);
                break;
            case "box":
                var plane = item.GetProperty("plane");
                PlaneFields.Check(plane);
                CheckPlane(plane);
                foreach (var axis in new[] { "x", "y", "z" })
                    Interval(item.GetProperty(axis), axis);
                break;
            case "triangle-mesh":
            case "mesh":
                CheckMesh(item, kind == "mesh" ? "faces" : "triangles");
                break;
            case "group":
                CheckGroupDepth(depth);
                // Validate each member as geometry. The branch reader handles null slots.
                var index = 0;
                foreach (var member in Elements(item.GetProperty("members"), "members", 1))
                {
                    try { CheckItem(member, version, kinds, depth + 1); }
                    catch (CollectionFormatException error)
                    {
                        throw new CollectionFormatException(error.Diagnostic.Within($"members/{index}"));
                    }
                    index++;
                }
                break;
            case "brep-step":
                if (!StepText.IsPart21(Text(item.GetProperty("step"), "step")))
                    throw CollectionFormatException.At("INVALID_STEP", "Expected a bounded STEP Part 21 document.", "step");
                break;
            default:
                throw CollectionFormatException.At("UNSUPPORTED_GEOMETRY", "This geometry kind has no Nuncius converter.", "kind");
        }
        if (item.TryGetProperty("domain", out var domain))
            Interval(domain, "domain");
    }

    private static void CheckSpline(JsonElement item)
    {
        var degree = Integer(item.GetProperty("degree"), "degree");
        var points = item.GetProperty("points");
        foreach (var p in Elements(points, "points", 2)) Coordinates(p, "points");
        var count = points.GetArrayLength();
        if (degree is < 1 or > 25 || degree >= count) throw Invalid("Invalid NURBS degree.", "degree");
        var periodic = item.GetProperty("periodic");
        if (periodic.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid("Expected a periodicity flag.", "periodic");
        var weights = item.GetProperty("weights");
        RequireLength(weights, count, "weights");
        foreach (var w in weights.EnumerateArray())
            if (Number(w, "weights") <= 0) throw Invalid("Expected positive NURBS weights.", "weights");
        var knots = item.GetProperty("knots");
        var previous = double.NegativeInfinity;
        foreach (var k in Elements(knots, "knots", count + degree + 1))
        {
            var knot = Number(k, "knots");
            if (knot < previous) throw Invalid("Expected nondecreasing knots.", "knots");
            previous = knot;
        }
        var pad = knots.GetArrayLength() - count - degree - 1;
        if ((periodic.GetBoolean() ? pad < 1 || pad > degree : pad != 0)
            || knots[degree].GetDouble() >= knots[knots.GetArrayLength() - degree - 1].GetDouble())
            throw Invalid("The knot vector does not match the control points and degree.", "knots");
    }

    // Build and JSON validation both count enclosing groups, starting at zero for a branch item.
    internal static void CheckGroupDepth(int depth)
    {
        if (depth >= MaxGroupDepth)
            throw CollectionFormatException.At("CONTENT_TOO_LARGE", "The group exceeds the collection's nesting limit.", "members");
    }

    private static void CheckPolyline(JsonElement item)
    {
        var closedValue = item.GetProperty("closed");
        if (closedValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw Invalid("Expected a Boolean closure flag.", "closed");
        var closed = closedValue.GetBoolean();
        var points = Elements(item.GetProperty("points"), "points", closed ? 3 : 2);
        points.MoveNext();
        var first = Coordinates(points.Current, "points", 0);
        var second = first;
        var previous = first;
        var hasThird = false;
        var index = 1;
        while (points.MoveNext())
        {
            var current = Coordinates(points.Current, "points", index);
            if (previous == current)
                throw Invalid("A polyline segment has zero length.", IndexedField("points", index));
            if (index == 1)
                second = current;
            hasThird |= current != first && current != second;
            previous = current;
            index++;
        }
        // Closure is carried separately in the contract, so the closing vertex is implicit.
        if (closed && (previous == first || !hasThird))
            throw Invalid("A closed polyline needs three distinct vertices and no repeated closing vertex.", "points");
    }

    private static void CheckPlane(JsonElement item)
    {
        Coordinates(item.GetProperty("origin"), "origin");
        var normal = (Vector3d)Coordinates(item.GetProperty("normal"), "normal");
        var direction = (Vector3d)Coordinates(item.GetProperty("direction"), "direction");
        var length = Math.Sqrt(normal.SquareLength);
        if (!double.IsFinite(length) || length <= MinimumPlaneAxis)
            throw Invalid("A plane needs a nonzero normal.", "normal");
        var width = Math.Sqrt(Vector3d.CrossProduct(normal / length, direction).SquareLength);
        if (!double.IsFinite(width) || width <= MinimumPlaneAxis)
            throw Invalid("A plane's direction and normal must not be parallel.", "direction");
    }

    private static void CheckMesh(JsonElement item, string faceField)
    {
        var positions = item.GetProperty("positions");
        var vertices = Elements(positions, "positions", 3);
        var points = new Point3d[positions.GetArrayLength()];
        var index = 0;
        foreach (var vertex in vertices)
        {
            points[index] = Coordinates(vertex, "positions", index);
            index++;
        }

        index = 0;
        foreach (var face in Elements(item.GetProperty(faceField), faceField, 1))
        {
            var quad = faceField == "faces" && face.ValueKind == JsonValueKind.Array && face.GetArrayLength() == 4;
            RequireLength(face, quad ? 4 : 3, faceField, index);
            int Vertex(int corner)
            {
                var vertex = Integer(face[corner], faceField, index);
                return vertex < points.Length ? vertex : throw CollectionFormatException.At("MESH_INDEX_OUT_OF_RANGE",
                    "A face refers to a missing vertex.", IndexedField(faceField, index));
            }
            void CheckArea(int a, int b, int c)
            {
                var normal = Vector3d.CrossProduct(points[b] - points[a], points[c] - points[a]);
                if (!normal.IsValid || normal.IsZero) throw Invalid("A triangle must have finite, nonzero area.", IndexedField(faceField, index));
            }
            int a = Vertex(0), b = Vertex(1), c = Vertex(2);
            CheckArea(a, b, c);
            if (quad)
            {
                int d = Vertex(3);
                if (b == d) throw Invalid("A quad requires four distinct vertices.", IndexedField(faceField, index));
                CheckArea(a, c, d);
            }
            index++;
        }

        if (item.TryGetProperty("normals", out var normals))
        {
            RequireLength(normals, points.Length, "normals");
            foreach (var normal in normals.EnumerateArray())
            {
                var n = Coordinates(normal, "normals");
                if (!((Vector3f)(Vector3d)n).IsValid) throw Invalid("A normal must fit in a finite float.", "normals");
            }
        }
        if (item.TryGetProperty("colors", out var colors))
        {
            RequireLength(colors, points.Length, "colors");
            foreach (var color in colors.EnumerateArray())
            {
                RequireLength(color, 4, "colors");
                if (color.EnumerateArray().Any(v => Number(v, "colors") is < 0 or > 1))
                    throw Invalid("Color channels must be between zero and one.", "colors");
            }
        }
    }

    private static Point3d Coordinates(JsonElement value, string field, int index = -1)
    {
        RequireLength(value, 3, field, index);
        return new Point3d(Number(value[0], field, index), Number(value[1], field, index), Number(value[2], field, index));
    }

    private static void Interval(JsonElement value, string field)
    {
        RequireLength(value, 2, field);
        if (Number(value[0], field) >= Number(value[1], field))
            throw Invalid("Expected a strictly increasing interval.", field);
    }

    private static void RequireLength(JsonElement value, int count, string field, int index = -1)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != count)
            throw Invalid($"Expected exactly {count} values.", IndexedField(field, index));
    }

    private static JsonElement.ArrayEnumerator Elements(JsonElement value, string field, int minimum = 0)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < minimum)
            throw Invalid($"Expected an array with at least {minimum} elements.", field);
        return value.EnumerateArray();
    }

    private static int Integer(JsonElement value, string field, int index = -1)
    {
        var number = Number(value, field, index);
        if (number < 0 || number > int.MaxValue || number != Math.Truncate(number))
            throw Invalid("Expected a nonnegative 32-bit integer.", IndexedField(field, index));
        return (int)number;
    }

    private static double Number(JsonElement value, string field, int index = -1) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number
            : throw Invalid("Expected a finite number.", IndexedField(field, index));

    private static string Text(JsonElement value, string field) =>
        value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw Invalid("Expected a string.", field);

    private static JsonElement ReadContract()
    {
        using var resource = typeof(GeometryCollection).Assembly
            .GetManifestResourceStream(typeof(GeometryCollection), "geometry-collection.schema.json")
            ?? throw new InvalidOperationException("The Tor API geometry collection schema is missing.");
        return JsonSerializer.Deserialize<JsonElement>(resource);
    }

    // Project the contract's object fields once. The geometry checks handle tuple contents in one pass.
    private sealed record ObjectFields(string[] Required, Dictionary<string, string[]?> Allowed)
    {
        internal static ObjectFields Read(JsonElement definition)
        {
            var sources = definition.TryGetProperty("$ref", out var reference)
                ? new[] { definition, Definitions.GetProperty(reference.GetString()!["#/$defs/".Length..]) }
                : new[] { definition };
            var required = sources.SelectMany(source => source.TryGetProperty("required", out var names)
                ? Strings(names) : Array.Empty<string>()).ToArray();
            // Selecting a geometry definition already validates the kind value.
            var allowed = sources.SelectMany(source => source.GetProperty("properties").EnumerateObject())
                .ToDictionary(property => property.Name,
                    property => property.Name == "kind" ? null : AllowedValues(property.Value), StringComparer.Ordinal);
            return new(required, allowed);
        }

        private static string[] Strings(JsonElement values) =>
            values.EnumerateArray().Select(value => value.GetString()!).ToArray();

        private static string[]? AllowedValues(JsonElement definition)
        {
            if (definition.TryGetProperty("const", out var literal))
                return new[] { literal.GetString()! };
            return definition.TryGetProperty("enum", out var values) ? Strings(values) : null;
        }

        internal void Check(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object)
                throw Invalid("Expected an object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                var name = property.Name;
                if (!Allowed.TryGetValue(name, out var choices) || !seen.Add(name))
                    throw Invalid("Unexpected or repeated property.", name);
                if (choices != null && (property.Value.ValueKind != JsonValueKind.String ||
                    !choices.Contains(property.Value.GetString(), StringComparer.Ordinal)))
                    throw Invalid($"Expected {string.Join(" or ", choices)}.", name);
            }
            foreach (var name in Required)
                if (!seen.Contains(name))
                    throw Invalid("Missing required property.", name);
        }
    }

    private static string IndexedField(string field, int index) => index < 0 ? field : $"{field}[{index}]";

    private static CollectionFormatException Invalid(string message, string? field = null) =>
        CollectionFormatException.At("INVALID_GEOMETRY", message, field);
}
