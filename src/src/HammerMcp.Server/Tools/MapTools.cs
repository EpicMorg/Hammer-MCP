using System.ComponentModel;
using System.Runtime.Versioning;
using HammerMcp.Core.Fgd;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Reading the saved map and the game's FGD: entities with outputs, I/O graph, entity class reference, validation.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class MapTools(HammerTarget target, GameData gameData)
{
    [McpServerTool(Name = "game_configs", ReadOnly = true)]
    [Description("Hammer's game configurations (from GameConfig.txt / hammerplusplus_gameconfig.txt next to the attached Hammer): FGD files, game dir, map dir, compile tools; and which one applies to the open map.")]
    public object GameConfigs()
    {
        var s = gameData.Select();
        return new
        {
            configFile = s.ConfigFile,
            active = s.Active?.Name,
            problem = s.Problem,
            configs = s.Configs.Select(c => new { c.Name, fgd = c.FgdFiles, c.GameDir, c.MapDir, c.BspDir, tools = c.Tools }),
        };
    }

    [McpServerTool(Name = "fgd_class", ReadOnly = true)]
    [Description("Reference for an entity class from the game's FGD (with everything inherited from base classes): description, keyvalues (type, default, choices / flags), inputs, outputs, editor helpers.")]
    public object FgdClass(
        [Description("Entity class, e.g. light, trigger_multiple, prop_dynamic")] string className,
        [Description("Game config name if Hammer has several (see game_configs)")] string? configName = null)
    {
        var (fgd, error) = LoadFgd(configName);
        if (fgd is null)
            return new { error };
        var cls = fgd.Resolve(className);
        if (cls is null)
            return new { error = $"class '{className}' is not in the FGD", similar = Similar(fgd, className) };
        return new
        {
            cls.Name,
            kind = cls.Kind,
            cls.Description,
            bases = cls.Bases,
            helpers = cls.Behaviours.Select(b => $"{b.Name}({b.Arguments})"),
            editor = cls.Metadata.Count > 0 ? cls.Metadata : null,
            keyvalues = cls.Properties.Select(p => new
            {
                p.Name,
                p.Type,
                display = p.DisplayName,
                @default = p.DefaultValue,
                p.Description,
                readOnly = p.ReadOnly ? true : (bool?)null,
                options = p.Options.Count == 0 ? null : p.Options.Select(o => o.On is null ? $"{o.Value} = {o.Label}" : $"{o.Value} = {o.Label}{(o.On == true ? " (on)" : "")}"),
            }),
            inputs = cls.Inputs.Select(i => new { i.Name, i.Type, i.Description }),
            outputs = cls.Outputs.Select(o => new { o.Name, o.Type, o.Description }),
            source = cls.SourceFile,
        };
    }

    [McpServerTool(Name = "fgd_search", ReadOnly = true)]
    [Description("Find entity classes in the game's FGD whose name or description contains the text (e.g. 'door', 'spawn', 'sound'). Base classes are excluded.")]
    public object FgdSearch(string text, int limit = 30, string? configName = null)
    {
        var (fgd, error) = LoadFgd(configName);
        if (fgd is null)
            return new { error };
        var hits = fgd.Classes
            .Where(c => !c.IsBase && (c.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || c.Description?.Contains(text, StringComparison.OrdinalIgnoreCase) == true))
            .OrderBy(c => c.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(c => c.Name)
            .ToList();
        return new
        {
            total = hits.Count,
            classes = hits.Take(Math.Clamp(limit, 1, 200)).Select(c => new
            {
                c.Name,
                kind = c.Kind,
                description = c.Description is { Length: > 160 } d ? d[..160] + "…" : c.Description,
            }),
        };
    }

    [McpServerTool(Name = "check_model_clipping", ReadOnly = true)]
    [Description("Props of the saved Source 1 map that go into brushes or into each other, measured on the model's own triangles (in the first frame of its first sequence, as Hammer draws it) and on its collision model (.phy). Kinds, worst first: buried (the whole model is inside one brush; sunk into several brushes at once it gives a hit for each), through (it comes out on the other side of the brush), sunk (goes in), prop (two props), terrain (it goes into a displacement: normal for rocks and trees, one hit per prop with the deepest place), under (wholly behind a displacement, less than 16 units below its surface: lost in the ground, or it hangs in a room below), collision (only the collision models meet, nothing shows), box (model geometry unreadable: only the boxes overlap). depth = how deep the visible model goes, collisionDepth = the same for its collision model; units. A lamp set 2 units into a wall is normal: judge by kind, depth and place, and look before calling it a mistake. Triggers, clips and other invisible volumes are ignored.")]
    public object CheckModelClipping(string? configName = null,
        [Description("Ignore anything shallower, in units")] float minDepth = 1, int limit = 50)
    {
        var (path, _) = target.MapSource(false);
        if (path is null || !string.Equals(Path.GetExtension(path), ".vmf", StringComparison.OrdinalIgnoreCase))
            return new { error = "open a saved Source 1 VMF" };
        var selection = gameData.Select(configName);
        if (selection.Active is null || gameData.Assets(selection.Active) is not {} assets)
            return new { error = selection.Problem ?? "could not resolve model search paths for this game config" };
        try
        {
            return ModelClipping.Check(path, assets, Depth(minDepth), Math.Clamp(limit, 1, 1000));
        }
        catch (InvalidDataException e)
        {
            return new { error = e.Message };
        }
    }

    [McpServerTool(Name = "check_brush_overlaps", ReadOnly = true)]
    [Description("Brushes of the saved Source 1 map that share volume: duplicate (same body twice), inside (one wholly inside another), overlap. depth = the shortest move that separates them, units. World brushes and func_* entities; triggers, clips, sky and other invisible volumes are ignored, displacement brushes are only listed. func_detail running into a wall is common and harmless; duplicates and overlapping world brushes usually are mistakes.")]
    public object CheckBrushOverlaps([Description("Ignore anything shallower, in units")] float minDepth = 1, int limit = 50)
    {
        var (path, _) = target.MapSource(false);
        if (path is null || !string.Equals(Path.GetExtension(path), ".vmf", StringComparison.OrdinalIgnoreCase))
            return new { error = "open a saved Source 1 VMF" };
        try
        {
            using var reader = new StreamReader(path);
            return BrushOverlaps.Check(reader, Depth(minDepth), Math.Clamp(limit, 1, 1000));
        }
        catch (InvalidDataException e)
        {
            return new { error = e.Message };
        }
    }

    private static float Depth(float v) => float.IsFinite(v) ? Math.Clamp(v, 0.1f, 1024) : 1;

    [McpServerTool(Name = "check_cubemaps", ReadOnly = true)]
    [Description("env_cubemap entities of the map: placement (inside a wall, two at one place, assigned to faces that no longer exist) and parallax correction in the way the game does it - Black Mesa: parallax with boxmin / boxmax on the cubemap; Mapbase, Strata and other custom VBSPs: a parallax_obb brush named in parallaxobb (missing, ambiguous, not a box, cubemap outside it, volumes nobody uses); HammerAddons post-compiler (Reactive Drop): comp_cubemap_parallax, the nearest one whose radius reaches the cubemap (none in reach, cubemap outside its box). correction = on, off or broken. Off is not an error: outdoors it is right, in a box-shaped room with reflective floors the reflections will drift.")]
    public object CheckCubemaps(bool fromAutosave = false, string? configName = null)
    {
        var (path, source) = target.MapSource(fromAutosave);
        if (path is null)
            return new { error = "no saved map open in the attached Hammer" };
        VmfBrushSnapshot? brushes = null;
        string? note = null;
        if (string.Equals(Path.GetExtension(path), ".vmf", StringComparison.OrdinalIgnoreCase))
            try
            {
                using var reader = new StreamReader(path);
                brushes = VmfBrushSnapshot.Parse(reader);
            }
            catch (InvalidDataException e)
            {
                note = $"brush geometry not checked: {e.Message}";
            }
        CubemapCheck.Scheme? scheme = null;
        var fgd = LoadFgd(configName).Fgd;
        if (fgd?.Resolve("env_cubemap") is { } cls)
            scheme = cls.Properties.Any(p => p.Name.Equals("parallaxobb", StringComparison.OrdinalIgnoreCase)) ? CubemapCheck.Scheme.Brush
                : cls.Properties.Any(p => p.Name.Equals("boxmin", StringComparison.OrdinalIgnoreCase)) ? CubemapCheck.Scheme.Box
                : fgd.Resolve("comp_cubemap_parallax") is not null ? CubemapCheck.Scheme.Room
                : null; // a stock FGD: the map may still carry the keys of a custom compiler
        return new { source, note, result = CubemapCheck.Check(MapEntities.Read(path), brushes, scheme) };
    }

    [McpServerTool(Name = "get_entity", ReadOnly = true)]
    [Description("One entity of the SAVED map by id (from list_entities): all keyvalues, its outputs, and outputs of other entities that target it by name.")]
    public object GetEntity(int id, [Description("Read the newest autosave if it is newer than the saved map (Hammer++, stock, Strata); Source 2: forces an autosave first, i.e. reads Hammer's current unsaved state")] bool fromAutosave = false)
    {
        var (entities, error) = LoadMap(fromAutosave);
        if (entities is null)
            return new { error };
        var e = entities.FirstOrDefault(x => x.Id == id);
        if (e is null)
            return new { error = $"no entity with id {id} in the saved map" };
        return new
        {
            source = _source,
            e.Id,
            className = e.ClassName,
            origin = e.Origin is { } o ? new[] { o.X, o.Y, o.Z } : null,
            // brush entities without an origin are addressed by the centre of their brushes
            center = e.Origin is null && e.BoundsCenter is { } bc ? new[] { bc.X, bc.Y, bc.Z } : null,
            e.Hidden,
            brushEntity = e.HasBrushes,
            keyValues = e.KeyValues,
            outputs = e.AllOutputs.Select(Format),
            targetedBy = e.TargetName is null ? [] : Inbound(entities, e.TargetName),
        };
    }

    [McpServerTool(Name = "find_io", ReadOnly = true)]
    [Description("Map logic around a name in the SAVED map: entities with that targetname, their outputs, and every output that targets the name (wildcards like door_* in targets are matched).")]
    public object FindIo(string targetName, [Description("Read the newest autosave if it is newer than the saved map (Hammer++, stock, Strata); Source 2: forces an autosave first, i.e. reads Hammer's current unsaved state")] bool fromAutosave = false)
    {
        var (entities, error) = LoadMap(fromAutosave);
        if (entities is null)
            return new { error };
        var named = entities.Where(e => string.Equals(e.TargetName, targetName, StringComparison.OrdinalIgnoreCase)).ToList();
        return new
        {
            source = _source,
            entities = named.Select(e => new { e.Id, className = e.ClassName, outputs = e.AllOutputs.Select(Format) }),
            targetedBy = Inbound(entities, targetName),
        };
    }

    [McpServerTool(Name = "validate_map", ReadOnly = true)]
    [Description("Checks the SAVED map against the game's FGD: unknown entity classes, outputs to names that do not exist, output / input names the FGD does not know, keyvalues missing from the FGD. Returns problems grouped by kind (capped by 'limit').")]
    public object ValidateMap(int limit = 50, string? configName = null, bool fromAutosave = false)
    {
        var (entities, error) = LoadMap(fromAutosave);
        if (entities is null)
            return new { error };
        var (fgd, fgdError) = LoadFgd(configName);
        if (fgd is null)
            return new { error = fgdError };

        var r = MapValidator.Validate(entities, fgd);
        var cap = Math.Clamp(limit, 1, 1000);
        return new
        {
            source = _source,
            entities = entities.Count,
            fgdClasses = fgd.Classes.Count(),
            unknownClasses = new { count = r.UnknownClasses.Count, items = r.UnknownClasses.Take(cap) },
            outputsToMissingTargets = new { count = r.MissingTargets.Count, items = r.MissingTargets.Take(cap) },
            unknownOutputNames = new { count = r.UnknownOutputs.Count, items = r.UnknownOutputs.Take(cap) },
            inputsTargetDoesNotHave = new { count = r.UnknownInputs.Count, items = r.UnknownInputs.Take(cap) },
            keyValuesNotInFgd = new { count = r.UnknownKeyValues.Count, items = r.UnknownKeyValues.Take(cap) },
            outputsAsKeyValues = new { count = r.OutputsAsKeyValues.Count, note = "outputs stored as plain keyvalues (set through the shell channel): they fire in game but Hammer's Outputs tab does not show them; targets and inputs are checked like real outputs", items = r.OutputsAsKeyValues.Take(cap) },
            quotesInsideValues = new { count = r.QuotesInsideValues.Count, note = "Hammer and vbsp cut such a value at the inner quote; use single quotes or none", items = r.QuotesInsideValues.Take(cap) },
            fgdWarnings = fgd.Warnings.Take(20),
        };
    }

    private static List<object> Inbound(List<VmfEntity> entities, string name) =>
        [.. entities.SelectMany(e => e.AllOutputs
                .Where(c => string.Equals(c.Target, name, StringComparison.OrdinalIgnoreCase)
                            || (c.Target.EndsWith('*') && name.StartsWith(c.Target[..^1], StringComparison.OrdinalIgnoreCase)))
                .Select(c => (object)new { fromId = e.Id, fromClass = e.ClassName, fromName = e.TargetName, connection = Format(c) }))];

    private static string Format(VmfConnection c) => MapValidator.Format(c);

    private static IEnumerable<string> Similar(FgdDocument fgd, string name) =>
        fgd.Classes.Where(c => !c.IsBase && (c.Name.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(c.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(c => c.Name).Take(10);

    private (FgdDocument? Fgd, string? Error) LoadFgd(string? configName)
    {
        var s = gameData.Select(configName);
        if (s.Active is null)
            return (null, s.Problem);
        if (s.Active.FgdFiles.Count == 0)
            return (null, $"game config '{s.Active.Name}' lists no FGD files");
        return (gameData.Fgd(s.Active), null);
    }

    private (List<VmfEntity>? Entities, string? Error) LoadMap(bool fromAutosave = false)
    {
        var (path, source) = target.MapSource(fromAutosave);
        _source = source;
        return path is null ? (null, "no saved map open in the attached Hammer") : (MapEntities.Read(path), null);
    }

    private string _source = "";
}
