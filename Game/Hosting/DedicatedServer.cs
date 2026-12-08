using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Localization;

namespace MobileLauncher.Patches.Hosting;

internal static class DedicatedServer
{
    private static readonly FieldInfo LocalServer = typeof(Main).GetField("tServer",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
        ?? throw new MissingFieldException(typeof(Main).FullName, "tServer");

    [DllImport("main", EntryPoint = "tml_pocket_bridge_start_dedicated_server")]
    private static extern int StartService([MarshalAs(UnmanagedType.LPUTF8Str)] string arguments);

    private delegate void Submit(Action<Main> original, Main self);

    internal static IDisposable Install() =>
        new Hook(HostSession.Method(typeof(Main), "OnSubmitServerPassword"), (Submit)CreateRoom);

    private static void CreateRoom(Action<Main> original, Main self)
    {
        try
        {
            var args = new List<string> {
                "-server", "-autoshutdown", "-password", Netplay.ServerPassword ?? "",
                "-lang", Language.ActiveCulture.LegacyId.ToString(CultureInfo.InvariantCulture),
                Main.ActiveWorldFileData.IsCloudSave ? "-cloudworld" : "-world", Main.worldPathName,
                "-worldrollbackstokeep", Main.WorldRollingBackupsCountToKeep.ToString(CultureInfo.InvariantCulture),
                "-port", Netplay.ListenPort.ToString(CultureInfo.InvariantCulture),
                "-modpath", Program.LaunchParameters.GetValueOrDefault("-modpath") ?? Path.Combine(Main.SavePath, "Mods")
            };
            foreach (var option in new[] { "-tmlsavedirectory", "-savedirectory", "-loadlib" })
                if (Program.LaunchParameters.TryGetValue(option, out var value)) args.AddRange([option, value]);

            int pid = StartService(JsonSerializer.Serialize(args));
            if (pid <= 0) throw new InvalidOperationException("无法启动独立服务器，或上一个服务器仍在关闭。");
            var server = Process.GetProcessById(pid);
            LocalServer.SetValue(null, server);
            Netplay.SetRemoteIP("127.0.0.1");
            Main.autoPass = true;
            Main.statusText = Lang.menu[8].Value;
            Netplay.StartTcpClient();
            Main.menuMode = 10;
            _ = WatchStartup(server);
        }
        catch (Exception error)
        {
            Patcher.Log("Dedicated server launch failed.", error);
            Utils.ShowFancyErrorMessage(error.Message, 0);
        }
    }

    private static async Task WatchStartup(Process server)
    {
        while (LocalServer.GetValue(null) == server && Main.gameMenu && !server.HasExited)
            await Task.Delay(500).ConfigureAwait(false);
        if (!server.HasExited) return;
        Main.QueueMainThreadAction(() => {
            if (LocalServer.GetValue(null) != server || !Main.gameMenu || Netplay.Disconnect) return;
            Netplay.Disconnect = true;
            Utils.ShowFancyErrorMessage("原版服务器在连接前退出，请检查 dotnet-server.log。", 0);
        });
    }

    internal static async Task WatchOwner()
    {
        while (Environment.GetEnvironmentVariable("TML_SERVER_OWNER_EXITED") != "1")
            await Task.Delay(1000).ConfigureAwait(false);
        // Use the same exit request as the server's console so that it saves the world.
        Netplay.Disconnect = true;
    }
}
