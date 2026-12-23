using System.Globalization;
using System.Numerics;

namespace HammerMcp.Core.Maps;

/// <summary>
/// env_cubemap placement and parallax correction. Two ways to correct: Black Mesa keeps a box on the cubemap itself (parallax 0/1,
/// boxmin / boxmax relative to it); Mapbase, Strata and other custom VBSPs name a parallax_obb brush entity (parallaxobb).
/// </summary>
public static class CubemapCheck
{
    public enum Scheme { None, Box, Brush }

    /// <param name="Correction">on, off, or broken (asked for, but it will not work).</param>
    /// <param name="Problems">What is wrong.</param>
    /// <param name="Notes">What may be intended but is worth a look.</param>
    public sealed record Probe(int Id, float[]? Origin, string Correction, string? Volume, IReadOnlyList<string> Problems, IReadOnlyList<string> Notes);

    public sealed record Report(string Scheme, int Total, int Corrected, int Uncorrected, int WithProblems, IReadOnlyList<Probe> Probes, IReadOnlyList<string> MapProblems);

    /// <param name="scheme">What the game's FGD offers; null = tell from the keys the map uses.</param>
    public static Report Check(IReadOnlyList<VmfEntity> entities, VmfBrushSnapshot? map, Scheme? scheme = null)
    {
        bool Is(VmfEntity e, string name) => e.ClassName.Equals(name, StringComparison.OrdinalIgnoreCase);
        var cubemaps = entities.Where(e => Is(e, "env_cubemap")).ToList();
        var volumes = entities.Where(e => Is(e, "parallax_obb") || Is(e, "parallax_cubemap_volume")).ToList();
        scheme ??= volumes.Count > 0 || cubemaps.Any(e => !string.IsNullOrWhiteSpace(Value(e, "parallaxobb"))) ? Scheme.Brush
            : cubemaps.Any(e => Value(e, "parallax") is not null) ? Scheme.Box : Scheme.None;
        var solids = map is null ? [] : MapSolid.Read(map).Solids.Where(s => s.Brush.EntityId is null).ToList();
        var faceIds = map?.Brushes.SelectMany(b => b.Faces).Select(f => f.Id).ToHashSet();
        var bodies = map?.Brushes.Where(b => b.EntityId is not null).ToLookup(b => b.EntityId!.Value);
        var mapProblems = new List<string>();
        var probes = new List<Probe>();
        foreach (var e in cubemaps)
        {
            var problems = new List<string>();
            var notes = new List<string>();
            var correction = "off";
            string? volume = null;
            if (e.Origin is not { } origin)
                problems.Add("no origin");
            else
            {
                if (solids.FirstOrDefault(s => s.Body.DepthOf(origin) > 0) is { } wall)
                    problems.Add($"inside world brush {wall.Brush.Id}: it will capture nothing useful");
                foreach (var twin in cubemaps.Where(o => o.Id < e.Id && o.Origin is { } at && Vector3.Distance(at, origin) < 1))
                    problems.Add($"at the same place as env_cubemap {twin.Id}");
                if (scheme == Scheme.Box)
                    (correction, volume) = Box(e, problems, notes);
                else if (scheme == Scheme.Brush)
                    (correction, volume) = Brush(e, origin, volumes, bodies, problems, notes);
            }
            if (faceIds is not null && Value(e, "sides") is { Length: > 0 } sides
                && sides.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(s => !int.TryParse(s, out var id) || !faceIds.Contains(id)).ToList() is { Count: > 0 } lost)
                problems.Add($"assigned to brush faces that are not in the map: {string.Join(' ', lost.Take(10))}{(lost.Count > 10 ? " ..." : "")}");
            probes.Add(new(e.Id, e.Origin is { } o2 ? [o2.X, o2.Y, o2.Z] : null, correction, volume, problems, notes));
        }
        var used = cubemaps.Select(e => Value(e, "parallaxobb")).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (scheme == Scheme.Brush)
            foreach (var v in volumes.Where(v => Is(v, "parallax_obb") && (string.IsNullOrEmpty(v.TargetName) || !used.Contains(v.TargetName))))
                mapProblems.Add($"parallax_obb {v.Id}{(string.IsNullOrEmpty(v.TargetName) ? " has no name" : $" '{v.TargetName}'")}: no env_cubemap uses it");
        if (cubemaps.Count == 0)
            mapProblems.Add("the map has no env_cubemap: reflective materials use the engine's default");
        var on = probes.Count(p => p.Correction == "on");
        return new(scheme switch { Scheme.Box => "boxmin / boxmax on env_cubemap (Black Mesa)", Scheme.Brush => "parallax_obb brush (Mapbase, Strata)", _ => "none" },
            probes.Count, on, probes.Count(p => p.Correction == "off"), probes.Count(p => p.Problems.Count > 0),
            [.. probes.OrderByDescending(p => p.Problems.Count > 0).ThenByDescending(p => p.Notes.Count > 0)], mapProblems);
    }

    private static (string, string?) Box(VmfEntity e, List<string> problems, List<string> notes)
    {
        var mode = Value(e, "parallax") ?? "0";
        var untouched = Value(e, "boxmin") is null or "-96 -96 -96" && Value(e, "boxmax") is null or "96 96 96";
        if (mode == "0")
        {
            if (!untouched)
                notes.Add("a correction box is set, but parallax is off");
            return ("off", null);
        }
        if (mode != "1")
        {
            problems.Add($"parallax is '{mode}', must be 0 or 1");
            return ("broken", null);
        }
        var before = problems.Count;
        var min = Bound(e, "boxmin", problems);
        var max = Bound(e, "boxmax", problems);
        if (min is { } lo && max is { } hi)
        {
            if (lo.X >= hi.X || lo.Y >= hi.Y || lo.Z >= hi.Z)
                problems.Add("boxmin must be below boxmax on every axis");
            else if (lo.X > 0 || lo.Y > 0 || lo.Z > 0 || hi.X < 0 || hi.Y < 0 || hi.Z < 0)
                problems.Add("the box does not contain the cubemap (boxmin / boxmax are relative to it)");
            else if (lo.X == 0 || lo.Y == 0 || lo.Z == 0 || hi.X == 0 || hi.Y == 0 || hi.Z == 0)
                notes.Add("the cubemap is on the very edge of its box");
            else if (untouched)
                notes.Add("parallax is on, but the box still has the default size (96 units each way): fit it to the room");
        }
        return (problems.Count > before ? "broken" : "on", min is null || max is null ? null : $"{Text(min.Value)} .. {Text(max.Value)}");
    }

    private static (string, string?) Brush(VmfEntity e, Vector3 origin, List<VmfEntity> volumes, ILookup<int, VmfBrush>? bodies, List<string> problems, List<string> notes)
    {
        var name = Value(e, "parallaxobb");
        if (string.IsNullOrWhiteSpace(name))
        {
            if (volumes.Any(v => v.Bounds is { } b && origin.X > b.Min.X && origin.Y > b.Min.Y && origin.Z > b.Min.Z
                                 && origin.X < b.Max.X && origin.Y < b.Max.Y && origin.Z < b.Max.Z && v.ClassName.Equals("parallax_obb", StringComparison.OrdinalIgnoreCase)))
                notes.Add("stands inside a parallax_obb but does not name it");
            return ("off", null);
        }
        var before = problems.Count;
        var named = volumes.Where(v => name.Equals(v.TargetName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count == 0)
            problems.Add($"parallaxobb names '{name}', but no parallax_obb has this name");
        else if (named.Count > 1)
            problems.Add($"{named.Count} parallax volumes are named '{name}': which one is used is not defined");
        else if (bodies is not null)
        {
            var brushes = bodies[named[0].Id].ToList();
            if (brushes.Count != 1)
                problems.Add($"parallax_obb '{name}' has {brushes.Count} brushes, must have one");
            else if (ConvexSolid.FromBrush(brushes[0]) is not { } body || !IsBox(body))
                problems.Add($"parallax_obb '{name}' is not a box (six sides at right angles; it may be rotated)");
            else if (body.DepthOf(origin) < 0)
                problems.Add($"the cubemap is outside its parallax_obb '{name}'");
        }
        return (problems.Count > before ? "broken" : "on", name);
    }

    private static bool IsBox(ConvexSolid body)
    {
        if (body.Sides.Length != 6 || body.Faces.Any(f => f.Length != 4))
            return false;
        return body.Sides.All(a => body.Sides.Count(b => Vector3.Dot(a.Normal, b.Normal) < -0.999f) == 1
                                   && body.Sides.Count(b => MathF.Abs(Vector3.Dot(a.Normal, b.Normal)) < 0.001f) == 4);
    }

    private static string? Value(VmfEntity e, string key) => e.KeyValues.GetValueOrDefault(key);

    private static Vector3? Bound(VmfEntity e, string key, List<string> problems)
    {
        if (VmfEntities.ParseVector(Value(e, key)) is { } v && float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z))
            return v;
        problems.Add(Value(e, key) is null ? $"{key} is missing from the map" : $"{key} must be three numbers");
        return null;
    }

    private static string Text(Vector3 v) => string.Create(CultureInfo.InvariantCulture, $"{v.X} {v.Y} {v.Z}");
}
