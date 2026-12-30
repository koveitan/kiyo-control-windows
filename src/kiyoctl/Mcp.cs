using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Kiyo.Core;
using Kiyo.Windows;

namespace KiyoCtl;

/// <summary>Runs the MCP server on stdin/stdout, passing tool calls on to the Kiyo Control app.</summary>
internal static class Mcp
{
    private const string NotReachable =
        "Kiyo Control can't be reached. Ask the user to open Kiyo Control and turn on \"Allow AI Assistants to Control the Camera\" " +
        "in its tray menu.";

    public static int Run()
    {
        // stdin and stdout belong to the protocol: UTF-8 without a byte order mark, one message per line.
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };
        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "dev";
        var server = new McpServer(version, Call);
        while (input.ReadLine() is string line)
        {
            if (line.Length > 0 && server.Handle(line) is string reply) output.WriteLine(reply);
        }
        return 0;
    }

    private static ToolResult Call(string tool, JsonElement arguments)
    {
        try
        {
            var request = ToolRequest.Encode(tool, arguments);
            byte[] reply;
            try { reply = AssistantPipe.Send(request); }
            catch (Exception e) when (IsUnreachable(e))
            {
                if (!OpenApp()) return ToolResult.Error(NotReachable);
                reply = AssistantPipe.Send(request);
            }
            return JsonSerializer.Deserialize<ToolResult>(reply) ?? ToolResult.Error(NotReachable);
        }
        catch (Exception e) when (IsUnreachable(e) || e is JsonException) { return ToolResult.Error(NotReachable); }
    }

    private static bool IsUnreachable(Exception e) => e is IOException or TimeoutException or UnauthorizedAccessException;

    /// <summary>
    /// Starts the app in the tray if it isn't running, and waits until it answers. Not when the user hasn't allowed
    /// assistants: it would start and still refuse.
    /// </summary>
    private static bool OpenApp()
    {
        var app = Path.Combine(AppContext.BaseDirectory, "KiyoControl.exe");
        if (!Allowed() || !File.Exists(app) || Process.GetProcessesByName("KiyoControl").Length > 0) return false;
        try
        {
            // Through the shell, so the app does not inherit this program's stdin and stdout.
            using var _ = Process.Start(new ProcessStartInfo(app, "--background") { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception) { return false; }

        var probe = ToolRequest.Encode("get_settings", default);
        for (var i = 0; i < 16; i++)
        {
            try { AssistantPipe.Send(probe); return true; }
            catch (Exception e) when (IsUnreachable(e)) { Thread.Sleep(500); }
        }
        return false;
    }

    private static bool Allowed()
    {
        try
        {
            using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(ProfileStore.DefaultRoot, "app-settings.json")));
            return settings.RootElement.TryGetProperty("AllowAssistant", out var allow) && allow.ValueKind == JsonValueKind.True;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return false; }
    }
}
