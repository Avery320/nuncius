using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;
using Torquetum.Nuncius;

if (args.Length is < 2 or > 3 || (args.Length == 3 && args[2] != "--exchange"))
    throw new ArgumentException("Usage: Nuncius.Checks <Nuncius.gha> <geometry-collection-basic.json> [--exchange]");

AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[0]));
await NuncChecks.Run(args[1], args.Length == 3);

// Run offline checks by default. The exchange check requires a paired local Asterism graph.
internal static class NuncChecks
{
    internal static async Task Run(string fixturePath, bool exchange)
    {
        var basic = File.ReadAllText(fixturePath);
        var fixtures = Path.GetDirectoryName(Path.GetFullPath(fixturePath))!;
        var cad = File.ReadAllText(Path.Combine(fixtures, "geometry-collection.json"));
        CheckGeometry(basic, cad);
        CheckGroup(Parse(File.ReadAllText(Path.Combine(fixtures, "geometry-collection-group.json"))));
        CheckMesh(Parse(File.ReadAllText(Path.Combine(fixtures, "geometry-collection-mesh.json"))));
        CheckCurves(Parse(File.ReadAllText(Path.Combine(fixtures, "geometry-collection-curves.json"))));
        if (exchange)
            await CheckExchange(Parse(basic), JsonNode.Parse(cad)!, Console.ReadLine() ?? "");
    }

    static GeometryCollection Parse(string json) =>
        GeometryCollection.FromUtf8(System.Text.Encoding.UTF8.GetBytes(json));

    static void CheckCurves(GeometryCollection fixture)
    {
        var diagnostics = new List<CollectionDiagnostic>();
        var input = GeometryCollectionConverter.Unpack(fixture, 1000, diagnostics, null)!;
        var wire = GeometryCollectionConverter.Build(input, 0.001, diagnostics, null)!;
        var output = GeometryCollectionConverter.Unpack(wire, 1000, diagnostics, null)!;
        Check(diagnostics.Count == 0, string.Join(", ", diagnostics));
        var items = wire.Payload.GetProperty("branches")[0].GetProperty("items");
        Check(items.EnumerateArray().Select(i => i.GetProperty("kind").GetString())
            .SequenceEqual(new[] { "circle", "arc", "nurbs", "nurbs", "nurbs" }), "editable curve kinds");
        var originals = fixture.Payload.GetProperty("branches")[0].GetProperty("items");
        for (int i = 2; i < items.GetArrayLength(); i++)
        {
            var expected = originals[i];
            Check(items[i].GetProperty("periodic").GetBoolean() == expected.GetProperty("periodic").GetBoolean()
                && items[i].GetProperty("degree").GetInt32() == expected.GetProperty("degree").GetInt32()
                && items[i].GetProperty("points").GetArrayLength() == expected.GetProperty("points").GetArrayLength(), $"NURBS {i} poles and seam");
            foreach (var field in new[] { "weights", "knots" })
                Check(items[i].GetProperty(field).EnumerateArray().Select(n => n.GetDouble())
                    .SequenceEqual(expected.GetProperty(field).EnumerateArray().Select(n => n.GetDouble())), $"NURBS {i} {field}");
        }
        for (var i = 0; i < items.GetArrayLength(); i++)
        {
            using var a = ((GH_Curve)input.Branches[0][i]).Value;
            using var b = ((GH_Curve)output.Branches[0][i]).Value;
            Check(a.Domain == b.Domain && a.IsClosed == b.IsClosed && a.IsPeriodic == b.IsPeriodic, "curve domain and closure");
            foreach (var f in new[] { 0, 0.08, 0.23, 0.5, 0.71, 0.94, 1 })
            {
                var t = a.Domain.ParameterAt(f);
                Check(a.PointAt(t).DistanceTo(b.PointAt(t)) < 1e-6, $"curve {i} at {t}");
            }
        }
    }

    static void CheckMesh(GeometryCollection fixture)
    {
        var diagnostics = new List<CollectionDiagnostic>();
        var input = GeometryCollectionConverter.Unpack(fixture, 1000, diagnostics, null)!;
        var wire = GeometryCollectionConverter.Build(input, 0.001, diagnostics, null)!;
        var output = GeometryCollectionConverter.Unpack(wire, 1000, diagnostics, null)!;
        using var a = ((GH_Mesh)input.Branches[0][0]).Value;
        using var b = ((GH_Mesh)output.Branches[0][0]).Value;
        Check(diagnostics.Count == 0 && a.Faces.QuadCount == 1 && b.Faces.SequenceEqual(a.Faces)
            && b.Vertices.SequenceEqual(a.Vertices) && a.Normals.Count == 5 && b.Normals.SequenceEqual(a.Normals)
            && b.VertexColors.SequenceEqual(a.VertexColors), "native mesh topology, index order, vertex normals and colors");
        Check(b.VertexColors[3].ToArgb() == System.Drawing.Color.FromArgb(255, 51, 102, 153).ToArgb()
            && b.VertexColors[4].A == 128, "linear vertex RGB and opacity round-trip through sRGB bytes");
    }

    static void CheckGeometry(string basic, string cad)
    {
        var collection = Parse(basic);
        Check(collection.BranchCount == 3 && collection.SlotCount == 7 && collection.GeometryCount == 6,
            "shared mixed-geometry fixture");
        var tree = JsonNode.Parse(basic)!;
        tree["schemaVersion"] = 2;
        Reject(tree, "schemaVersion");
        tree["schemaVersion"] = "0.0";

        var branch = tree["branches"]![2]!["items"]!;
        var frame = branch[2]!["plane"]!.AsObject();
        frame["extra"] = true;
        Reject(tree, "extra");
        frame.Remove("extra");
        branch[1]!.AsObject().Remove("normal");
        Reject(tree, "normal");

        // Keep an empty branch and a null slot to exercise the original tree layout.
        tree["branches"]![2]!["items"] = new JsonArray();
        tree["branches"]![0]!["items"]![2]!.AsObject().Remove("domain");
        var metresPerCentimetre = GeometryCollectionConverter.MetresPerUnit(UnitSystem.Centimeters);
        var diagnostics = new List<CollectionDiagnostic>();
        var geometry = GeometryCollectionConverter.Unpack(Parse(tree.ToJsonString()), 1 / metresPerCentimetre, diagnostics, null)!;
        Check(geometry.Paths[2].Indices.SequenceEqual(new[] { 3, 0, 7 })
            && geometry.Branches[0][1] == null && geometry.Branches[1].Count == 0, "Grasshopper tree structure");
        Check(geometry.Branches[0][0] is GH_Point point && point.Value == new Point3d(100, 200, 300), "metres to centimetres");
        var roundTrip = GeometryCollectionConverter.Build(geometry, metresPerCentimetre, diagnostics, null);
        Check(roundTrip != null && diagnostics.Count == 0
            && roundTrip.Payload.GetProperty("branches")[0].GetProperty("items")[0].GetProperty("position")[0].GetDouble() == 1,
            "centimetres to metres");

        var path = geometry.Paths[1];
        using var quad = new Mesh();
        quad.Vertices.Add(0, 0, 0);
        quad.Vertices.Add(100, 0, 0);
        quad.Vertices.Add(100, 100, 0);
        quad.Vertices.Add(0, 100, 0);
        quad.Faces.AddFace(0, 1, 2, 3);
        geometry.Append(new GH_Mesh(quad), path);
        var polygons = GeometryCollectionConverter.Build(geometry, metresPerCentimetre, diagnostics, null);
        Check(diagnostics.Count == 0
            && polygons?.Payload.GetProperty("branches")[1].GetProperty("items")[0].GetProperty("faces")[0].GetArrayLength() == 4
            && quad.Faces.QuadCount == 1, "one Rhino quad remains one face");
        geometry.Append(new GH_Integer(1), path);
        Check(GeometryCollectionConverter.Build(geometry, metresPerCentimetre, diagnostics, null) == null
            && diagnostics.Count == 1 && diagnostics[0] is { Code: "UNSUPPORTED_GEOMETRY", ItemIndex: 1, Path: { } failedPath }
            && failedPath.SequenceEqual(path.Indices), "conversion errors retain their source location");

        var cadTree = JsonNode.Parse(cad)!;
        var stepItem = cadTree["branches"]![0]!["items"]![0]!;
        stepItem["shapeType"] = "mesh";
        Reject(cadTree, "shapeType");
        var step = Parse(cad).Payload.GetProperty("branches")[0].GetProperty("items")[0].GetProperty("step").GetString()!;
        var sanitized = StepText.SanitizeExport(step.Replace("Open CASCADE Shape Model", "/private/source.stp"));
        Check(!sanitized.Contains("/private/source.stp", StringComparison.Ordinal)
            && sanitized[sanitized.IndexOf("DATA;", StringComparison.Ordinal)..] ==
               step[step.IndexOf("DATA;", StringComparison.Ordinal)..], "STEP export keeps geometry and strips private metadata");
        Console.WriteLine("PASS V0.0 collection, Rhino conversion and diagnostics, Grasshopper data trees and STEP sanitization.");

        static void Reject(JsonNode tree, string field)
        {
            try { Parse(tree.ToJsonString()); }
            catch (CollectionFormatException error) when (error.Diagnostic.Field == field) { return; }
            throw new InvalidOperationException($"The collection with invalid {field} was accepted.");
        }
    }

    // Use the shared fixture to exercise native groups and tree slots with a millimetre document scale.
    static void CheckGroup(GeometryCollection collection)
    {
        var metresPerMillimetre = GeometryCollectionConverter.MetresPerUnit(UnitSystem.Millimeters);
        var diagnostics = new List<CollectionDiagnostic>();
        var tree = GeometryCollectionConverter.Unpack(collection, 1 / metresPerMillimetre, diagnostics, null);
        var outer = tree?.Branches[0][0] as GH_GeometryGroup ?? throw new InvalidOperationException("Expected a native group.");
        var inner = outer.Objects[1] as GH_GeometryGroup ?? throw new InvalidOperationException("Expected a nested group.");
        Check(tree!.Branches[0].Count == 3 && tree.Branches[0][1] == null && tree.Branches[1].Count == 0
            && outer.Objects[0] is GH_Point point && Math.Abs(point.Value.X - 1493) < 1e-9
            && inner.Objects[0] is GH_Line && inner.Objects[1] is GH_Mesh, "group type, units, member order and tree slots");
        var roundTrip = GeometryCollectionConverter.Build(tree, metresPerMillimetre, diagnostics, null);
        var items = roundTrip?.Payload.GetProperty("branches")[0].GetProperty("items");
        Check(diagnostics.Count == 0 && items is { } result && result.GetArrayLength() == 3
            && result[0].GetProperty("members")[1].GetProperty("members")[1].GetProperty("kind").GetString() == "triangle-mesh"
            && result[1].ValueKind == JsonValueKind.Null, "native Grasshopper group builds as one nested collection item");
        // Inject an invalid member so the diagnostic must retain both the tree slot and the inner path.
        inner.Objects.Add(null!);
        Check(GeometryCollectionConverter.Build(tree, metresPerMillimetre, diagnostics, null) == null
            && diagnostics.Single() is { ItemIndex: 0, Field: "members/1/members/2", Path: { } path }
            && path.SequenceEqual(new[] { 2, 0 }), "group conversion failure retains the member location");
        Console.WriteLine("PASS native Grasshopper groups, nested members and member diagnostics.");
    }

    static async Task CheckExchange(GeometryCollection basic, JsonNode cad, string invite)
    {
        const ulong documentId = 41;
        const string id = "fixture";
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        var session = await NuncClient.PairAsync(invite, documentId, token);
        Check(!session.IsValidFor(documentId + 1), "pairing is scoped to its Grasshopper document");
        var status = await NuncClient.ReadProjectAsync(session, documentId, token);
        Check(status.CanWrite, "the paired Project accepts writes");

        var initial = await RoundTrip(basic);
        Check(initial[0].GetProperty("items")[1].ValueKind == JsonValueKind.Null
            && initial[1].GetProperty("items").GetArrayLength() == 0, "HTTP read preserves null and empty branches");

        // Write a different value to the same ID and verify that Read returns that publication.
        cad["branches"]![2]!["items"]![0]!["position"]![0] = 1.493;
        var final = await RoundTrip(Parse(cad.ToJsonString()));
        Check(final[2].GetProperty("items")[0].GetProperty("position")[0].GetDouble() == 1.493
            && final[0].GetProperty("items")[0].GetProperty("shapeType").GetString() == "solid"
            && final[0].GetProperty("items")[2].GetProperty("shapeType").GetString() == "face"
            && final[2].GetProperty("items")[1].GetProperty("shapeType").GetString() == "shell",
            "same ID reads the updated point and exact STEP shapes");
        Console.WriteLine("PASS live C# pairing, send, receipt and 1493 mm mixed geometry readback.");

        async Task<JsonElement> RoundTrip(GeometryCollection value)
        {
            await NuncClient.SendGeometryAsync(session, documentId, id, value, Guid.NewGuid(), null, token);
            Console.WriteLine("In Asterism, press Read on Geometry Input and Send on Geometry Output. Then press Enter here.");
            Check(Console.ReadLine() != null, "manual Asterism exchange confirmed");
            var published = await NuncClient.ReadGeometryAsync(session, documentId, id, token);
            var branches = published.Collection.Payload.GetProperty("branches");
            await NuncClient.AcknowledgeAsync(session, documentId, published, token);
            return branches;
        }
    }

    static void Check(bool condition, string label)
    {
        if (!condition)
            throw new InvalidOperationException($"Failed: {label}.");
    }
}
