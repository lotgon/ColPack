using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using ColPack.Csv;
using Microsoft.Win32;

namespace ColPack.Cli
{
    // Windows Explorer integration, per user (HKCU\Software\Classes), no administrator rights:
    //   .colpack files: Open (unpack into %TEMP% and open the CSV with its default program), Unpack to CSV;
    //   .csv and .csv.zst files: Pack to .colpack.
    // The verbs run "colpack shell <verb> <file>": its console shows the work and stays open on an error.
    internal static partial class Program
    {
        private const string ProgId = "ColPack.File";
        private const string PackVerb = "ColPack.Pack";
        private const string ClassesRoot = @"Software\Classes";

        private static int Shell(Args a)
        {
            if (!OperatingSystem.IsWindows())
                throw new UsageException("'shell' is for Windows only");

            string verb = a.Positional(0, "install, uninstall, open, unpack or pack");
            switch (verb)
            {
                case "install":
                    a.EnsureAllUsed();
                    return Install();
                case "uninstall":
                    a.EnsureAllUsed();
                    return Uninstall();
                case "open":
                case "unpack":
                case "pack":
                    {
                        string file = a.Positional(1, "the file");
                        a.EnsureAllUsed();
                        return RunVerb(verb, Path.GetFullPath(file));
                    }
                default:
                    throw new UsageException($"unknown shell command '{verb}' (install, uninstall)");
            }
        }

        [SupportedOSPlatform("windows")]
        private static int Install()
        {
            string exe = Environment.ProcessPath ?? throw new UsageException("the path of colpack.exe is not known");
            string run = $"\"{exe}\" shell";

            using (var ext = Registry.CurrentUser.CreateSubKey($@"{ClassesRoot}\{ColPackFile.Extension}"))
            {
                ext.SetValue("", ProgId);
                ext.SetValue("Content Type", "application/x-colpack");
                using var progids = ext.CreateSubKey("OpenWithProgids");
                progids.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None);
            }

            using (var cls = Registry.CurrentUser.CreateSubKey($@"{ClassesRoot}\{ProgId}"))
            {
                cls.SetValue("", "ColPack table");
                cls.SetValue("FriendlyTypeName", "ColPack table");
                using (var icon = cls.CreateSubKey("DefaultIcon"))
                    icon.SetValue("", $"\"{exe}\",0");
                using (var shell = cls.CreateSubKey("shell"))
                    shell.SetValue("", "open");
                SetVerb(cls, "open", "Open as CSV", $"{run} open \"%1\"");
                SetVerb(cls, "unpack", "Unpack to CSV", $"{run} unpack \"%1\"");
            }

            using (var csv = Registry.CurrentUser.CreateSubKey($@"{ClassesRoot}\SystemFileAssociations\.csv\shell\{PackVerb}"))
            {
                csv.SetValue("", "Pack to .colpack");
                using var command = csv.CreateSubKey("command");
                command.SetValue("", $"{run} pack \"%1\"");
            }

            using (var zst = Registry.CurrentUser.CreateSubKey($@"{ClassesRoot}\SystemFileAssociations\.zst\shell\{PackVerb}"))
            {
                zst.SetValue("", "Pack to .colpack");
                zst.SetValue("AppliesTo", "System.FileName:\"*.csv.zst\"");
                using var command = zst.CreateSubKey("command");
                command.SetValue("", $"{run} pack \"%1\"");
            }

            NotifyAssociationsChanged();
            Console.Out.WriteLine($"installed for this user: {ColPackFile.Extension} files open as CSV; 'Pack to .colpack' on .csv and .csv.zst files. Commands run {exe}");
            Console.Out.WriteLine("Moved colpack.exe? Run 'colpack shell install' again from its new place. Remove with 'colpack shell uninstall'.");
            return ExitOk;
        }

        [SupportedOSPlatform("windows")]
        private static void SetVerb(RegistryKey cls, string verb, string label, string command)
        {
            using var key = cls.CreateSubKey($@"shell\{verb}");
            key.SetValue("", label);
            using var cmd = key.CreateSubKey("command");
            cmd.SetValue("", command);
        }

        [SupportedOSPlatform("windows")]
        private static int Uninstall()
        {
            var user = Registry.CurrentUser;

            using (var ext = user.OpenSubKey($@"{ClassesRoot}\{ColPackFile.Extension}", writable: true))
            {
                if (ext is not null)
                {
                    using (var progids = ext.OpenSubKey("OpenWithProgids", writable: true))
                        progids?.DeleteValue(ProgId, throwOnMissingValue: false);
                    if (ext.GetValue("") as string == ProgId)
                        ext.DeleteValue("");
                    ext.DeleteValue("Content Type", throwOnMissingValue: false);
                }
            }

            DeleteIfEmpty(user, $@"{ClassesRoot}\{ColPackFile.Extension}\OpenWithProgids");
            DeleteIfEmpty(user, $@"{ClassesRoot}\{ColPackFile.Extension}");
            user.DeleteSubKeyTree($@"{ClassesRoot}\{ProgId}", throwOnMissingSubKey: false);
            user.DeleteSubKeyTree($@"{ClassesRoot}\SystemFileAssociations\.csv\shell\{PackVerb}", throwOnMissingSubKey: false);
            user.DeleteSubKeyTree($@"{ClassesRoot}\SystemFileAssociations\.zst\shell\{PackVerb}", throwOnMissingSubKey: false);
            foreach (var path in new[] { @"SystemFileAssociations\.csv\shell", @"SystemFileAssociations\.csv", @"SystemFileAssociations\.zst\shell", @"SystemFileAssociations\.zst" })
                DeleteIfEmpty(user, $@"{ClassesRoot}\{path}");

            // What Explorer itself remembered about the extension (its "Open with" list and choice).
            try
            {
                user.DeleteSubKeyTree($@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{ColPackFile.Extension}", throwOnMissingSubKey: false);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                Console.Error.WriteLine($"colpack: Explorer's own record of {ColPackFile.Extension} stays (it is protected): {ex.Message}");
            }

            NotifyAssociationsChanged();
            Console.Out.WriteLine("uninstalled for this user");
            return ExitOk;
        }

        [SupportedOSPlatform("windows")]
        private static void DeleteIfEmpty(RegistryKey root, string path)
        {
            using (var key = root.OpenSubKey(path))
            {
                if (key is null || key.SubKeyCount > 0 || key.ValueCount > 0)
                    return;
            }
            root.DeleteSubKey(path, throwOnMissingSubKey: false);
        }

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

        private static void NotifyAssociationsChanged()
        {
            const int AssociationsChanged = 0x08000000;
            SHChangeNotify(AssociationsChanged, 0, IntPtr.Zero, IntPtr.Zero);
        }


        // === The verbs ===

        private static int RunVerb(string verb, string file)
        {
            try
            {
                switch (verb)
                {
                    case "open":
                        OpenAsCsv(file);
                        break;
                    case "unpack":
                        {
                            string target = NextTo(file, ".csv");
                            using var reader = ColPackReader.Open(file);
                            Console.Out.WriteLine($"unpacking {Path.GetFileName(file)} into {Path.GetFileName(target)}");
                            WriteAtomically(target, stream => CsvUnpacker.Unpack(reader, stream));
                            break;
                        }
                    case "pack":
                        {
                            string target = NextTo(file, ColPackFile.Extension);
                            Console.Out.WriteLine($"packing {Path.GetFileName(file)} into {Path.GetFileName(target)}");
                            var result = WriteAtomically(target, stream => CsvPacker.Pack(() => OpenCsv(file), stream, new CsvPackOptions()));
                            Console.Out.WriteLine(string.Create(CultureInfo.InvariantCulture,
                                $"{result.Rows:N0} rows, {result.FileBytes:N0} bytes ({(double)result.FileBytes / Math.Max(1, result.CsvBytes):P1} of the CSV)"));
                            break;
                        }
                }
                return ExitOk;
            }
            catch (Exception ex)
            {
                // Started from Explorer: the console would close before anyone could read the error.
                Console.Error.WriteLine("colpack: " + ex.Message);
                Console.Error.WriteLine("Press any key to close this window.");
                try { Console.ReadKey(intercept: true); } catch (InvalidOperationException) { }
                return ex is UsageException ? ExitUsage : ExitData;
            }
        }

        // "<name>.csv" next to "<name>.colpack" (or the reverse); refused when that file exists.
        private static string NextTo(string file, string extension)
        {
            string name = extension == ColPackFile.Extension ? DefaultOutput(file) : Path.ChangeExtension(file, extension);
            if (File.Exists(name))
                throw new UsageException($"'{Path.GetFileName(name)}' already exists next to it; move or delete it first");
            return name;
        }

        // Unpacks into %TEMP%\ColPack\<key>\<name>.csv (once per version of the file), read-only, and opens it.
        private static void OpenAsCsv(string file)
        {
            var info = new FileInfo(file);
            if (!info.Exists)
                throw new UsageException($"no file '{file}'");

            string root = Path.Combine(Path.GetTempPath(), "ColPack");
            string key = Hash($"{info.FullName.ToUpperInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}");
            string folder = Path.Combine(root, key);
            string csv = Path.Combine(folder, Path.GetFileNameWithoutExtension(file) + ".csv");

            if (!File.Exists(csv))
            {
                Directory.CreateDirectory(folder);
                Console.Out.WriteLine($"unpacking {info.Name} ({info.Length:N0} bytes)");
                using (var reader = ColPackReader.Open(file))
                    WriteAtomically(csv, stream => CsvUnpacker.Unpack(reader, stream));
                File.SetAttributes(csv, FileAttributes.ReadOnly);
            }

            Process.Start(new ProcessStartInfo(csv) { UseShellExecute = true })?.Dispose();
            CleanTemporary(root, keep: key);
        }

        private static string Hash(string text)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
            return System.Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
        }

        // Removes the unpacked files of earlier opens after a week; a file still open stays until next time.
        private static void CleanTemporary(string root, string keep)
        {
            try
            {
                foreach (var dir in new DirectoryInfo(root).EnumerateDirectories())
                {
                    if (dir.Name == keep || DateTime.UtcNow - dir.LastWriteTimeUtc < TimeSpan.FromDays(7))
                        continue;
                    try
                    {
                        foreach (var f in dir.EnumerateFiles())
                            f.Attributes = FileAttributes.Normal;
                        dir.Delete(recursive: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
