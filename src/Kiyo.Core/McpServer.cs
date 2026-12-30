using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiyo.Core;

/// <summary>
/// The Model Context Protocol over stdio, as far as tools need it. <c>kiyoctl mcp</c> runs this and passes tool
/// calls on to the app. https://modelcontextprotocol.io
/// </summary>
public sealed class McpServer(string version, Func<string, JsonElement, ToolResult> call)
{
    private static readonly string[] ProtocolVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];

    /// <summary>One line per message, so never indented; readable text instead of \u escapes.</summary>
    private static readonly JsonSerializerOptions Output = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Handles one line of input. Returns the reply line, or null for notifications.</summary>
    public string? Handle(string line)
    {
        JsonElement message;
        try
        {
            using var doc = JsonDocument.Parse(line);
            message = doc.RootElement.Clone();
        }
        catch (JsonException) { return Error(null, -32700, "Not a JSON-RPC message"); }
        if (message.ValueKind != JsonValueKind.Object) return Error(null, -32600, "Not a JSON-RPC message");
        if (!message.TryGetProperty("id", out var idElement) ||
            !message.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String) return null;

        var id = JsonNode.Parse(idElement.GetRawText());
        var method = m.GetString()!;
        var parameters = message.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
        switch (method)
        {
            case "initialize":
                var wanted = Text(parameters, "protocolVersion");
                return Result(id, new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersions.Contains(wanted) ? wanted : ProtocolVersions[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "kiyo-control", ["title"] = "Kiyo Control", ["version"] = version },
                    ["instructions"] = Instructions,
                });
            case "ping":
                return Result(id, new JsonObject());
            case "tools/list":
                return Result(id, new JsonObject { ["tools"] = Tools() });
            case "tools/call":
                if (Text(parameters, "name") is not string name || !ToolNames.Contains(name)) return Error(id, -32602, "Unknown tool");
                var result = call(name, parameters.TryGetProperty("arguments", out var a) ? a : default);
                var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = result.Text });
                if (result.Jpeg is byte[] jpeg)
                    content.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(jpeg), ["mimeType"] = "image/jpeg" });
                return Result(id, new JsonObject { ["content"] = content, ["isError"] = result.IsError });
            default:
                return Error(id, -32601, $"Unknown method {method}");
        }
    }

    private static string? Text(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Result(JsonNode? id, JsonNode result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString(Output);

    private static string Error(JsonNode? id, int code, string message) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString(Output);

    private const string Instructions =
        "Controls the user's Razer Kiyo webcam through the Kiyo Control app. When asked for good settings: read the " +
        "settings, take a photo, change what the picture needs, take another photo to compare, and repeat if needed. " +
        "Changes are live but not saved: tell the user what you changed and why, and save only when they agree; revert undoes them. " +
        "Tips: noiseReduction3D removes moving grain. antiFlicker must match the mains frequency. For video, a fixed shutter of " +
        "twice the frame rate and a fixed white balance keep the picture steady; auto is safer when the light changes. " +
        "HDR helps with bright windows but limits 1080p60 to 30 fps. hdr, lensCorrection and mjpegQuality are ignored while " +
        "another app is using the camera, so ask the user to close it first. Resolution and frame rate are chosen in the " +
        "recording app, not here.";

    private static readonly string[] ToolNames =
        ["get_settings", "change_settings", "take_photo", "save_profile", "switch_profile", "revert"];

    private static JsonArray Tools() =>
    [
        Tool("get_settings", "Read settings", "All camera settings with their current value and allowed values, and the saved profiles.", readOnly: true),
        Tool("change_settings", "Change settings", "Change one or more settings, live but not saved. Names and allowed values come from get_settings.",
            new JsonObject
            {
                ["settings"] = new JsonObject
                {
                    ["type"] = "object",
                    ["description"] = "Setting names with their new values, e.g. {\"hdr\": \"dark\", \"noiseReduction3D\": true}",
                },
            }, "settings"),
        Tool("take_photo", "Take a photo",
            "Take a photo with the camera, to judge the settings. Also measures a second of video for what a photo can't show: " +
            "moving grain and flicker. Takes a few seconds.", readOnly: true),
        Tool("save_profile", "Save profile", "Save the current settings, so they are applied whenever the camera is connected. Ask the user first.",
            new JsonObject
            {
                ["name"] = new JsonObject
                {
                    ["type"] = "string", ["description"] = "Name for a new profile. Leave out to overwrite the active profile.",
                },
            }),
        Tool("switch_profile", "Switch profile", "Apply a saved profile. Unsaved changes are lost.",
            new JsonObject { ["name"] = new JsonObject { ["type"] = "string" } }, "name"),
        Tool("revert", "Revert", "Undo unsaved changes: go back to the saved settings of the active profile."),
    ];

    private static JsonObject Tool(string name, string title, string description, JsonObject? properties = null, string? required = null, bool readOnly = false) => new()
    {
        ["name"] = name,
        ["title"] = title,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties ?? [],
            ["required"] = required is null ? [] : new JsonArray(required),
        },
        ["annotations"] = new JsonObject { ["readOnlyHint"] = readOnly, ["openWorldHint"] = false },
    };
}

/// <summary>A tool call on its way from <c>kiyoctl mcp</c> to the app.</summary>
public sealed record ToolRequest(string Tool, JsonElement Arguments)
{
    public static byte[] Encode(string tool, JsonElement arguments) => JsonSerializer.SerializeToUtf8Bytes(new JsonObject
    {
        ["tool"] = tool,
        ["arguments"] = arguments.ValueKind == JsonValueKind.Object ? JsonNode.Parse(arguments.GetRawText()) : new JsonObject(),
    });

    public static ToolRequest? Decode(byte[] data)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tool", out var tool) || tool.ValueKind != JsonValueKind.String) return null;
            return new(tool.GetString()!, root.TryGetProperty("arguments", out var a) ? a.Clone() : default);
        }
        catch (JsonException) { return null; }
    }
}
