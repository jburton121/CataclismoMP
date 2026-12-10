using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Setup
{
    private const string Title = "Cataclismo MP Setup";
    private const string Build = "26567702";
    private const string GameHash = "02FFFEBFEF67597E6011B36BEC8BAD6DEA761F341404FB777904F2ACB1E5AF75";
    private const string LoaderUrl = "https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip";
    private const string LoaderZipHash = "5B63D7D0E92A2448CCD13B738FF95FF1CC1026C6D718555D4DF8E6C824953AC4";
    private const string LoaderAssembly = @"BepInEx\core\BepInEx.Unity.IL2CPP.dll";
    private const string LoaderHash = "BD556379B6AD83F5FDC57B768776C1138BAD45EEF491D18F832806D5F1FFECAE";
    private const string DoorstopHash = "0F39399EBA05DEA9419781187AE2A6B0555AFCDF1859F1319B6213BE7729013B";

    [STAThread]
    private static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        try
        {
            var folder = args.Length == 1 ? args[0] : FindGame();
            if (folder == null)
            {
                using (var picker = new FolderBrowserDialog())
                {
                    picker.Description = "Select the Steam game folder containing Cataclismo.exe.";
                    picker.ShowNewFolderButton = false;
                    if (picker.ShowDialog() != DialogResult.OK)
                        return;
                    folder = picker.SelectedPath;
                }
            }
            var game = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
            using (var window = new Form())
            {
                window.Text = Title;
                window.ClientSize = new System.Drawing.Size(480, 92);
                window.StartPosition = FormStartPosition.CenterScreen;
                window.FormBorderStyle = FormBorderStyle.FixedDialog;
                window.ControlBox = false;
                window.Controls.Add(new Label { Text = "Setting up Cataclismo MP…", AutoSize = true, Left = 16, Top = 15 });
                window.Controls.Add(new ProgressBar { Left = 16, Top = 45, Width = 448, Style = ProgressBarStyle.Marquee });
                window.Shown += async (sender, eventArgs) =>
                {
                    try
                    {
                        var updated = await Task.Run(() => Install(game));
                        var result = updated ? "Cataclismo MP has been updated. Your settings were kept." : "Cataclismo MP is installed.";
                        MessageBox.Show(window, result + " Launch Cataclismo through Steam and choose Host Co-op or accept a friend’s invite.",
                            Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    catch (UnauthorizedAccessException error)
                    {
                        using (var identity = WindowsIdentity.GetCurrent())
                        {
                            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                                ReportFailure(error);
                            else
                                RequestWriteAccess(game);
                        }
                    }
                    catch (Exception error)
                    {
                        ReportFailure(error);
                    }
                    finally
                    {
                        window.Close();
                    }
                };
                Application.Run(window);
            }
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }
    }

    private static void ReportFailure(Exception error)
    {
        MessageBox.Show(error.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        Environment.ExitCode = 1;
    }

    private static void RequestWriteAccess(string game)
    {
        try
        {
            using (Process.Start(new ProcessStartInfo(Application.ExecutablePath, "\"" + game + "\"")
            {
                UseShellExecute = true,
                Verb = "runas"
            })) { }
        }
        catch (Win32Exception error)
        {
            ReportFailure(error);
        }
    }

    internal static string FindGame()
    {
        var steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
            ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        return FindInSteamLibraries(steam);
    }

    internal static string FindInSteamLibraries(string steam)
    {
        var libraries = new List<string> { steam };
        var listing = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(listing))
            foreach (Match match in Regex.Matches(File.ReadAllText(listing), @"""path""\s*""([^""]+)"""))
                libraries.Add(match.Groups[1].Value.Replace(@"\\", @"\"));

        foreach (var library in libraries)
        {
            var game = Path.Combine(library, "steamapps", "common", "Cataclismo");
            if (File.Exists(Path.Combine(game, "Cataclismo.exe")))
                return game;
        }
        return null;
    }

    internal static bool Install(string game)
    {
        ValidateGame(game);
        var plugin = Path.Combine(game, "BepInEx", "plugins", "CataclismoMP.dll");
        var config = Path.Combine(game, "BepInEx", "config", "cataclismomp.prototype.cfg");
        var updating = File.Exists(plugin);
        EnsureLoader(game, updating);
        using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("CataclismoMP.dll"))
            WriteAtomically(plugin, output => source.CopyTo(output));
        if (!updating || !File.Exists(config))
            SetIni(config, "Development", "EnableSteamLobby", "true");
        return updating;
    }

    private static void ValidateGame(string game)
    {
        var executable = Path.Combine(game, "Cataclismo.exe");
        var assembly = Path.Combine(game, "GameAssembly.dll");
        var manifest = Path.GetFullPath(Path.Combine(game, "..", "..", "appmanifest_1422440.acf"));
        if (!File.Exists(executable) || !File.Exists(assembly) || !File.Exists(manifest))
            throw new InvalidOperationException("This folder is missing the Cataclismo Steam installation. Select the folder from Steam’s Browse local files action.");
        var build = Regex.Match(File.ReadAllText(manifest), @"""buildid""\s*""(\d+)""").Groups[1].Value;
        if (build != Build || HashFile(assembly) != GameHash)
            throw new InvalidOperationException("This version of the installer requires Cataclismo Steam build " + Build + ". No files were installed.");

        foreach (var process in Process.GetProcessesByName("Cataclismo"))
            using (process)
            {
                string runningGame;
                try { runningGame = process.MainModule.FileName; }
                catch (Win32Exception) { continue; }
                catch (InvalidOperationException) { continue; }
                if (String.Equals(runningGame, executable, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Close Cataclismo before installing or updating the mod.");
            }
    }

    private static void EnsureLoader(string game, bool updating)
    {
        var core = Path.Combine(game, LoaderAssembly);
        var doorstop = Path.Combine(game, "winhttp.dll");
        var config = Path.Combine(game, "doorstop_config.ini");
        if (File.Exists(core) || File.Exists(doorstop) || File.Exists(config))
        {
            if (!File.Exists(core) || HashFile(core) != LoaderHash || !File.Exists(doorstop) || HashFile(doorstop) != DoorstopHash
                || !File.Exists(Path.Combine(game, "dotnet", "coreclr.dll")) || !File.Exists(config)
                || !File.ReadAllText(config).Contains(LoaderAssembly))
                throw new InvalidOperationException("A different or incomplete loader is installed. This setup requires BepInEx 6 IL2CPP x64 build 793.");
            if (!updating)
                SetIni(config, "General", "enabled", "true");
            return;
        }

        var writeProbe = Path.Combine(game, ".cataclismomp-" + Guid.NewGuid().ToString("N") + ".tmp");
        using (new FileStream(writeProbe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose)) { }

        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        byte[] loader;
        using (var client = new WebClient())
            loader = client.DownloadData(LoaderUrl);
        using (var source = new MemoryStream(loader))
        {
            if (Hash(source) != LoaderZipHash)
                throw new InvalidDataException("The BepInEx download did not match the expected checksum.");
            source.Position = 0;
            using (var archive = new ZipArchive(source, ZipArchiveMode.Read))
            {
                var installed = new List<string>();
                try
                {
                    foreach (var file in archive.Entries)
                    {
                        if (file.Name.Length == 0 || file.FullName == "changelog.txt")
                            continue;
                        var target = Path.GetFullPath(Path.Combine(game, file.FullName));
                        if (!target.StartsWith(game + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("The loader contains an invalid file path.");
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        using (var payload = file.Open())
                        using (var output = File.Open(target, FileMode.CreateNew, FileAccess.Write))
                        {
                            installed.Add(target);
                            payload.CopyTo(output);
                        }
                    }
                }
                catch
                {
                    foreach (var target in installed)
                        File.Delete(target);
                    throw;
                }
            }
        }
    }

    private static void SetIni(string path, string section, string key, string value)
    {
        var text = File.Exists(path) ? File.ReadAllText(path) : "";
        var lines = new List<string>(text.TrimEnd('\r', '\n').Split(new[] { "\r\n", "\n" }, StringSplitOptions.None));
        var heading = lines.FindIndex(line => line.Trim().Equals("[" + section + "]", StringComparison.OrdinalIgnoreCase));
        if (heading < 0)
        {
            if (text.Length > 0)
                lines.Add("");
            else
                lines.Clear();
            lines.Add("[" + section + "]");
            heading = lines.Count - 1;
        }
        var setting = key + " = " + value;
        var index = heading + 1;
        while (index < lines.Count && !lines[index].TrimStart().StartsWith("[", StringComparison.Ordinal))
        {
            if (Regex.IsMatch(lines[index], @"^\s*" + Regex.Escape(key) + @"\s*=", RegexOptions.IgnoreCase))
            {
                if (lines[index] == setting)
                    return;
                lines.RemoveAt(index);
                break;
            }
            index++;
        }
        lines.Insert(index, setting);
        var bytes = Encoding.UTF8.GetBytes(String.Join("\r\n", lines) + "\r\n");
        WriteAtomically(path, output => output.Write(bytes, 0, bytes.Length));
    }

    private static void WriteAtomically(string target, Action<Stream> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target));
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write))
                write(output);
            if (File.Exists(target))
                File.Replace(temporary, target, null);
            else
                File.Move(temporary, target);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string HashFile(string path)
    {
        using (var stream = File.OpenRead(path))
            return Hash(stream);
    }

    private static string Hash(Stream stream)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }
}
