using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using Kiyo.Core;
using Kiyo.Windows;

namespace KiyoControl;

/// <summary>
/// Lets an AI assistant (any MCP client) read and change the settings and take photos, through <c>kiyoctl mcp</c>.
/// Off until the user turns it on. Use on the UI thread.
/// </summary>
public sealed class AssistantControl : IDisposable
{
    private readonly AppModel _model;
    private readonly CameraTools _tools;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private AssistantPipeServer? _server;

    /// <summary>Why assistants can't connect although they are allowed, or null.</summary>
    public string? Problem { get; private set; }

    public AssistantControl(AppModel model, Func<Task<Photo>> takePhoto)
    {
        _model = model;
        _tools = new CameraTools(model.Controller, takePhoto);
        Update();
    }

    public bool Allowed
    {
        get => _model.Settings.AllowAssistant;
        set
        {
            if (value == Allowed) return;
            _model.Settings.AllowAssistant = value;
            _model.Settings.Save();
            Update();
        }
    }

    private void Update()
    {
        _server?.Dispose();
        _server = null;
        Problem = null;
        if (!Allowed) return;
        try { _server = new AssistantPipeServer(HandleAsync); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Problem = $"Could not start: {e.Message}"; }
    }

    /// <summary>Called on a background thread; the tools run on the UI thread, like clicks in the window.</summary>
    private async Task<byte[]> HandleAsync(byte[] data)
    {
        ToolResult result;
        try
        {
            result = ToolRequest.Decode(data) is not { } request ? ToolResult.Error("Bad request")
                : await await _dispatcher.InvokeAsync(async () =>
                {
                    // Turned off while this request was waiting.
                    if (!Allowed) return ToolResult.Error("AI assistants are not allowed to control the camera.");
                    try { return await _tools.RunAsync(request.Tool, request.Arguments); }
                    finally { _model.Perform(_ => { }); } // show the changes in the window
                });
        }
        catch (Exception e) { result = ToolResult.Error(e.Message); }
        return JsonSerializer.SerializeToUtf8Bytes(result);
    }

    public void Dispose()
    {
        _server?.Dispose();
        _server = null;
    }

    /// <summary>The program assistants start. It is installed next to the app.</summary>
    public static string Helper => Path.Combine(AppContext.BaseDirectory, "kiyoctl.exe");

    public static string CodeCommand => $"claude mcp add --scope user kiyo -- \"{Helper}\" mcp";

    public static string Config => new JsonObject
    {
        ["mcpServers"] = new JsonObject
        {
            ["kiyo"] = new JsonObject { ["command"] = Helper, ["args"] = new JsonArray("mcp") },
        },
    }.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
