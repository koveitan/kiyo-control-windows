using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using K = Kiyo.Core.KiyoControls;

namespace Kiyo.Core;

/// <summary>What a tool returns to the assistant: text, and for <c>take_photo</c> a JPEG.</summary>
public sealed record ToolResult(string Text, byte[]? Jpeg = null, bool IsError = false)
{
    public static ToolResult Error(string text) => new(text, IsError: true);
}

/// <summary>A picture from the camera, with measurements over about a second of video.</summary>
public sealed record Photo(byte[] Jpeg, VideoStats Stats);

/// <summary>A photo that could not be taken, with a reason for the user.</summary>
public sealed class PhotoException(string message) : Exception(message);

/// <summary>
/// The camera as tools for an AI assistant, on top of the controller the app's window uses, so changes show up
/// there right away. Use on the controller's thread.
/// </summary>
public sealed class CameraTools(CameraController controller, Func<Task<Photo>> takePhoto)
{
    public async Task<ToolResult> RunAsync(string tool, JsonElement arguments)
    {
        if (!controller.Connected) return ToolResult.Error("No Kiyo is connected.");
        try
        {
            switch (tool)
            {
                case "get_settings":
                    return new(Describe());
                case "change_settings":
                    if (Argument(arguments, "settings") is not { ValueKind: JsonValueKind.Object } settings || !settings.EnumerateObject().Any())
                        throw new Problem("Pass the settings to change, e.g. {\"settings\": {\"hdr\": \"dark\"}}.");
                    var requested = new Dictionary<string, JsonElement>();
                    foreach (var p in settings.EnumerateObject()) requested[p.Name] = p.Value;
                    Checked(() => ChangeSettings(requested));
                    var names = requested.Keys.Order(StringComparer.Ordinal).ToList();
                    return new($"Changed {string.Join(", ", names)}. Live on the camera, not saved yet.\n" + Describe(names));
                case "take_photo":
                    try
                    {
                        var photo = await takePhoto();
                        return new("What the camera sees now. " + photo.Stats.Summary, photo.Jpeg);
                    }
                    catch (PhotoException e) { return ToolResult.Error($"Could not take a photo: {e.Message}"); }
                case "save_profile":
                    Checked(() => Save(Text(arguments, "name")));
                    return new($"Saved as profile \"{controller.ActiveProfile}\".");
                case "switch_profile":
                    if (Text(arguments, "name") is not string name || !controller.ProfileNames.Contains(name))
                        throw new Problem($"No such profile. Profiles: {string.Join(", ", controller.ProfileNames)}.");
                    Checked(() => controller.SwitchProfile(name));
                    return new(Describe());
                case "revert":
                    // The camera can't be asked for Razer settings, so one the profile never stored has no value to go back to.
                    HashSet<string> KnownRazer() => Settings().Where(s => controller.SupportsRazer && s.Value is not null).Select(s => s.Name).ToHashSet();
                    var known = KnownRazer();
                    Checked(controller.Revert);
                    known.ExceptWith(KnownRazer());
                    return new($"Back to the saved settings of profile \"{controller.ActiveProfile}\"." + (known.Count == 0 ? "" :
                        $" The profile has no saved value for {string.Join(", ", known.Order(StringComparer.Ordinal))}, so the camera keeps what was last set there."));
                default:
                    throw new Problem($"Unknown tool {tool}.");
            }
        }
        catch (Problem p) { return ToolResult.Error(p.Message); }
    }

    private sealed class Problem(string message) : Exception(message);

    /// <summary>
    /// Runs an action and passes on the problem it reported, if any. The controller reports problems for the window;
    /// taking this one out keeps it from being shown twice, and an older one stays where it was.
    /// </summary>
    private void Checked(Action action)
    {
        var earlier = controller.LastError;
        controller.LastError = null;
        string? error;
        try { action(); }
        finally
        {
            error = controller.LastError;
            controller.LastError = earlier;
        }
        if (error is not null) throw new Problem(error);
    }

    private void Save(string? name)
    {
        name = name?.Trim() ?? "";
        if (name.Length == 0 || name == controller.ActiveProfile) controller.Save();
        else if (!controller.CreateProfile(name))
            throw new Problem("A profile with that name already exists. Pick another name, or leave it out to save to the active profile.");
    }

    // Settings

    /// <summary>
    /// One setting as the assistant sees it: plain names and units instead of raw camera values.
    /// <paramref name="Gate"/> names the auto toggle that must be off; <paramref name="Parse"/> checks a new value
    /// and returns how to apply it, or null when it is not allowed.
    /// </summary>
    private sealed record Setting(string Name, string Allowed, JsonNode? Value, Func<JsonElement, Change?> Parse, string? Gate = null);

    private abstract record Change;
    private sealed record ControlChange(CameraControl Control, int Value) : Change;
    private sealed record RazerChange(Action<RazerSettings> Apply) : Change;

    private void ApplyAll(List<ControlChange> controls, List<RazerChange> razer)
    {
        foreach (var c in controls) controller.Set(c.Control, c.Value);
        // All at once, so the video restarts at most once.
        if (razer.Count > 0) controller.SetRazer(s => razer.ForEach(r => r.Apply(s)));
    }

    private void ChangeSettings(Dictionary<string, JsonElement> requested)
    {
        var settings = Settings();
        // Check everything first, so a mistake never leaves half of the changes applied.
        if (requested.Keys.Order(StringComparer.Ordinal).FirstOrDefault(n => settings.All(s => s.Name != n)) is string unknown)
            throw new Problem($"Unknown setting {unknown}. Known: {string.Join(", ", settings.Select(s => s.Name))}.");
        var controls = new List<ControlChange>();
        var razer = new List<RazerChange>();
        foreach (var s in settings) // in safe order: auto toggles come before what they gate
        {
            if (!requested.TryGetValue(s.Name, out var value)) continue;
            var change = s.Parse(value) ?? throw new Problem($"{s.Name} must be {s.Allowed}.");
            if (s.Gate is string gate)
            {
                var auto = requested.TryGetValue(gate, out var g) && Bool(g) is bool wanted ? wanted
                    : settings.FirstOrDefault(x => x.Name == gate)?.Value?.GetValue<bool>() == true;
                if (auto) throw new Problem($"{s.Name} only works with {gate} off. Set {gate} to false as well.");
            }
            if (change is ControlChange c) controls.Add(c);
            else if (change is RazerChange r) razer.Add(r);
        }
        ApplyAll(controls, razer);
    }

    private static readonly JsonSerializerOptions Output = new() { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private string Describe(IReadOnlyCollection<string>? only = null)
    {
        controller.Refresh();
        var settings = new JsonObject();
        foreach (var s in Settings().Where(s => only is null || only.Contains(s.Name)).OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            var entry = new JsonObject { ["allowed"] = s.Allowed };
            if (s.Gate is not null) entry["needs"] = $"{s.Gate} off";
            entry["value"] = s.Value ?? "unknown";
            settings[s.Name] = entry;
        }
        var result = new JsonObject();
        if (only is null)
        {
            result["activeProfile"] = controller.ActiveProfile;
            result["camera"] = controller.Device.Name;
            result["profiles"] = new JsonArray([.. controller.ProfileNames.Select(n => (JsonNode)n)]);
        }
        result["settings"] = settings;
        result["unsavedChanges"] = controller.IsDirty;
        return result.ToJsonString(Output);
    }

    private List<Setting> Settings()
    {
        var list = controller.Device.Controls.Select(Standard).OfType<Setting>().ToList();
        if (controller.SupportsRazer) list.AddRange(Razer());
        return list;
    }

    private Setting? Standard(CameraControl c)
    {
        if (controller.Range(c) is not ControlRange r) return null;
        var raw = controller.Value(c);
        if (c.Id == K.AutoExposure.Id)
            return new(c.Id, "true or false", controller.IsAuto(c), v => Bool(v) is bool on ? new ControlChange(c, on ? K.ExposureAuto : K.ExposureManual) : null);
        if (c.Id == K.AntiFlicker.Id)
        {
            // Only what this camera offers: the Pro Ultra has no "off".
            var options = c.AvailableChoices(r).Select(x => (x.Value, Name: x.Label.Replace(" ", "").Replace("Off", "off"))).ToList();
            return new(c.Id, string.Join(" or ", options.Select(o => o.Name)) + ", to match the mains (50Hz in Europe, 60Hz in North America)",
                options.Where(o => o.Value == raw).Select(o => (JsonNode)o.Name).FirstOrDefault(),
                v => options.Where(o => v.ValueKind == JsonValueKind.String && o.Name == v.GetString()).Select(o => new ControlChange(c, o.Value)).FirstOrDefault());
        }
        if (c.Kind == ControlKind.Toggle || (c.Id == K.Backlight.Id && r is { Min: 0, Max: 1 }))
            return new(c.Id, "true or false", raw != 0, v => Bool(v) is bool on ? new ControlChange(c, on ? 1 : 0) : null);
        var unit = c.Id switch
        {
            "zoom" => " (100 = 1x)",
            "pan" or "tilt" => " degrees", // Windows reports degrees; the Mac version converts from arc seconds
            "whiteBalance" => " kelvin",
            "exposureTime" => " as a power of two in seconds (-6 = 1/64 s)",
            _ => "",
        };
        return new(c.Id, $"{r.Min} to {r.Max}{unit}, default {r.Default}", raw,
            v => Int(v, r.Min, Math.Max(r.Min, r.Max)) is int n ? new ControlChange(c, n) : null, c.ManualOnlyWhenOff);
    }

    private IEnumerable<Setting> Razer()
    {
        var now = controller.Razer;
        static Setting Toggle(string name, bool? value, Action<RazerSettings, bool> set) =>
            new(name, "true or false", value, v => Bool(v) is bool on ? new RazerChange(s => set(s, on)) : null);
        static Setting Choice<T>(string name, T? value, Action<RazerSettings, T> set) where T : struct, Enum
        {
            static string Name(T v) => v.ToString().ToLowerInvariant();
            return new(name, string.Join(", ", Enum.GetValues<T>().Select(Name)), value is T now ? Name(now) : null,
                v => Enum.GetValues<T>().Where(o => v.ValueKind == JsonValueKind.String && Name(o) == v.GetString())
                    .Select(o => new RazerChange(s => set(s, o))).FirstOrDefault());
        }
        var manual = K.AutoExposure.Id;
        return
        [
            Toggle("mirror", now.Mirror, (s, v) => s.Mirror = v),
            Toggle("noiseReduction3D", now.NoiseReduction3D, (s, v) => s.NoiseReduction3D = v),
            Toggle("noiseReduction2D", now.NoiseReduction2D, (s, v) => s.NoiseReduction2D = v),
            Toggle("faceFocus", now.FaceFocus, (s, v) => s.FaceFocus = v),
            Toggle("stylizedLighting", now.StylizedLighting, (s, v) => s.StylizedLighting = v),
            Toggle("responsiveTracking", now.ResponsiveTracking, (s, v) => s.ResponsiveTracking = v),
            Toggle("lensCorrection", now.LensCorrection, (s, v) => s.LensCorrection = v),
            Choice<RazerCommand.Metering>("metering", now.Metering, (s, v) => s.Metering = v),
            Choice<RazerCommand.HdrMode>("hdr", now.Hdr, (s, v) => s.Hdr = v),
            Choice<RazerCommand.MjpegMode>("mjpegQuality", now.Mjpeg, (s, v) =>
            {
                s.Mjpeg = v;
                if (v == RazerCommand.MjpegMode.Manual) s.MjpegLevel ??= RazerSettings.DefaultMjpegLevel;
            }),
            new("mjpegLevel", $"{RazerCommand.MjpegLevelMin} to {RazerCommand.MjpegLevelMax}; also sets mjpegQuality to manual", now.MjpegLevel,
                v => Int(v, RazerCommand.MjpegLevelMin, RazerCommand.MjpegLevelMax) is int level
                    ? new RazerChange(s => { s.Mjpeg = RazerCommand.MjpegMode.Manual; s.MjpegLevel = level; }) : null),
            new("exposureCompensation", "-3.0 to 3.0 EV", now.ExposureCompensation / 10.0,
                v => Number(v) is double ev and >= -3 and <= 3 ? new RazerChange(s => s.ExposureCompensation = (int)Math.Round(ev * 10)) : null),
            new("iso", string.Join(", ", RazerCommand.IsoSteps), now.Iso,
                v => Int(v, 100, 6400) is int iso && RazerCommand.IsoSteps.Contains(iso) ? new RazerChange(s => s.Iso = iso) : null, manual),
            new("shutter", "10 to 2000, as 1/x second (60 = 1/60 s)",
                now.ShutterMicroseconds is int us ? (int)Math.Round(1_000_000.0 / us) : null,
                v => Int(v, 10, 2000) is int x ? new RazerChange(s => s.ShutterMicroseconds = 1_000_000 / x) : null, manual),
        ];
    }

    // JSON values

    private static JsonElement? Argument(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var v) ? v : null;

    private static string? Text(JsonElement arguments, string name) =>
        Argument(arguments, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    private static bool? Bool(JsonElement v) => v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };

    private static double? Number(JsonElement v) =>
        v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;

    private static int? Int(JsonElement v, int min, int max) =>
        Number(v) is double d && d == Math.Floor(d) && d >= min && d <= max ? (int)d : null;
}
