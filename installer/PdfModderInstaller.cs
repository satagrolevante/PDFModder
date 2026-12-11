// PDF Modder installer. SPDX-License-Identifier: AGPL-3.0-only
// Build with the Windows .NET Framework C# 5 compiler; no downloaded runtime.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Instalar PDF Modder 1.7.0")]
[assembly: AssemblyProduct("PDF Modder")]
[assembly: AssemblyVersion("1.7.0.1")]
[assembly: AssemblyFileVersion("1.7.0.1")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace PdfModderInstallation
{
    internal sealed class Options
    {
        public string Directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PDFModder", "1.7.0");
        public string Report;
        public string PreviousDirectory;
        public int PreviousPid;
        public bool Silent, Shortcut = true, Launch, Update, RemovePrevious = true;
        public static Options Parse(string[] args)
        {
            var value = new Options();
            bool noLaunch = false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < args.Length; i++)
            {
                if (!seen.Add(args[i])) throw new ArgumentException("Opción repetida: " + args[i]);
                switch (args[i])
                {
                    case "--silent": value.Silent = true; break;
                    case "--update": value.Update = true; break;
                    case "--keep-previous": value.RemovePrevious = false; break;
                    case "--no-shortcut": value.Shortcut = false; break;
                    case "--no-launch": noLaunch = true; break;
                    case "--dir": case "--report": case "--previous-dir": case "--previous-pid":
                        string option = args[i];
                        if (++i == args.Length) throw new ArgumentException("Falta el valor de " + option);
                        if (option == "--dir") value.Directory = args[i];
                        else if (option == "--report") value.Report = args[i];
                        else if (option == "--previous-dir") value.PreviousDirectory = args[i];
                        else if (!Int32.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out value.PreviousPid) || value.PreviousPid <= 0)
                            throw new ArgumentException("Identificador del proceso anterior inválido.");
                        break;
                    default: throw new ArgumentException("Opción desconocida: " + args[i]);
                }
            }
            if (value.PreviousPid != 0 && String.IsNullOrEmpty(value.PreviousDirectory))
                throw new ArgumentException("Falta la carpeta de la aplicación anterior.");
            if (value.Update)
            {
                value.Launch = !noLaunch;
                if (value.Report == null) value.Report = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PDFModder", "updates", "actualizacion-" + Guid.NewGuid().ToString("N") + ".json");
            }
            return value;
        }
    }

    internal sealed class Result
    {
        public bool ok;
        public string directory, backup, error, diagnostic;
        public string previous_directory, previous_version, uninstall_report;
        public bool previous_removed;
        public List<string> removed_versions = new List<string>();
        public int removed_installations, cached_installers_removed;
        public long reclaimed_bytes;
        public int files;
        public double elapsed_seconds;
        public List<string> warnings = new List<string>();
    }

    internal sealed class ExpectedFile
    {
        public string Hash, Relative;
        public long Size;
    }

    internal sealed class PreviousInstallation
    {
        public string Directory, Version, UninstallerHash;
    }

    internal sealed class FileAccessRetry
    {
        readonly Action<int, string> progress;
        int remainingMilliseconds;

        internal FileAccessRetry(Action<int, string> progress, int milliseconds)
        {
            this.progress = progress;
            remainingMilliseconds = milliseconds;
        }

        internal T Run<T>(string operation, string path, Func<T> action)
        {
            int delay = 200;
            while (true)
            {
                try { return action(); }
                catch (Exception ex)
                {
                    if (!CanRetry(ex)) throw;
                    if (remainingMilliseconds == 0)
                        throw new IOException("Windows no permitió " + operation + ": " + path + ".\r\n" + ex.Message, ex);
                    int wait = Math.Min(delay, remainingMilliseconds);
                    progress(-1, "Esperando a que Windows permita " + operation + "…\r\n" + path);
                    System.Threading.Thread.Sleep(wait);
                    remainingMilliseconds -= wait;
                    delay = Math.Min(delay * 2, 1000);
                }
            }
        }

        internal void Run(string operation, string path, Action action)
        {
            Run(operation, path, delegate { action(); return true; });
        }

        static bool CanRetry(Exception error)
        {
            // Access denied can also be temporary when a newly written executable is scanned.
            uint code = unchecked((uint)error.HResult);
            return code == 0x80070005 || code == 0x80070020 || code == 0x80070021;
        }
    }

    internal static class Installer
    {
        static Installer()
        {
            AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
            AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
        }
        const string Marker = ".pdfmodder-installation.json";
        const string PendingMarker = ".pdfmodder-installation.pending";
        const string FileManifest = ".pdfmodder-files.tsv";
        const string AppId = "PDFModder.Windows.PerUser";
        const string Version = "1.7.0";
        const int InstallerRevision = 1;
        const string UninstallRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PDFModder-1.7.0";
        const string DocumentProgId = "PDFModder.Document";
        const string ApplicationRegistryPath = @"Software\Classes\Applications\PDFModder.exe";
        const string DocumentRegistryPath = @"Software\Classes\PDFModder.Document";
        const string OpenWithRegistryPath = @"Software\Classes\.pdf\OpenWithProgids";
        const string CapabilitiesRegistryPath = @"Software\PDFModder\Capabilities";
        const string RegisteredApplicationsRegistryPath = @"Software\RegisteredApplications";
        const string ShellConvertClsid = "{2C75E6DF-A2CB-49C1-871F-B0D9E30CB26E}";
        const string ShellCombineClsid = "{F43E797E-C01B-4C4E-929A-1C6258406FC5}";
        const uint ShellAssociationChanged = 0x08000000; // SHCNE_ASSOCCHANGED
        // A test harness can replace this field with an isolated registry root.
        // Production always starts with the current user's hive; no command-line override.
        internal static RegistryKey UserRegistryRoot = Registry.CurrentUser;
        internal static string PreviousInstallationsRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PDFModder");
        internal static string UpdateCacheRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PDFModder", "updates");

        [DllImport("shell32.dll")]
        static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);

        static readonly string[] Critical = { "PDFModder.exe", "Desinstalar.exe", "PDFModderShellActions.exe", "_internal/shiboken6/Shiboken.pyd",
            "_internal/shiboken6/shiboken6.abi3.dll", "_internal/PySide6/Qt6Core.dll",
            "_internal/PySide6/Qt6Gui.dll", "_internal/PySide6/Qt6Widgets.dll",
            "_internal/PySide6/plugins/platforms/qwindows.dll" };

        internal static string Absolute(string value)
        {
            if (String.IsNullOrWhiteSpace(value) || !Path.IsPathRooted(value) ||
                (value.Length > 1 && value[1] == ':' && (value.Length < 3 || (value[2] != '\\' && value[2] != '/'))))
                throw new IOException("Seleccione una ruta absoluta de Windows.");
            string full = Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.Length < 4 || full.Equals(Path.GetPathRoot(full).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new IOException("No se puede instalar en la raíz de una unidad.");
            return full;
        }

        static bool Inside(string child, string parent)
        {
            return child.StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        static string Extended(string path)
        {
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path.Substring(2) : @"\\?\" + path;
        }

        static string DisplayPath(string path)
        {
            if (path == null) return null;
            if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + path.Substring(8);
            return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path.Substring(4) : path;
        }

        internal static void NoLinks(string path)
        {
            string cursor = Path.GetFullPath(path);
            while (!String.IsNullOrEmpty(cursor))
            {
                try
                {
                    if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("La ruta contiene un enlace o punto de redirección: " + cursor + ". Elija otra carpeta local.");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                cursor = Path.GetDirectoryName(cursor);
            }
        }

        static void CheckTree(string root)
        {
            NoLinks(root);
            var pending = new Stack<string>(); pending.Push(root);
            while (pending.Count > 0)
            {
                foreach (string path in System.IO.Directory.EnumerateFileSystemEntries(pending.Pop()))
                {
                    FileAttributes attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("La instalación contiene un enlace; no se moverá: " + path);
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                }
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);

        internal static string ReserveFreshDestination(string requested, out bool fresh)
        {
            NoLinks(requested);
            string target = requested;
            if (System.IO.Directory.Exists(requested) && !File.Exists(Path.Combine(requested, Marker))
                && File.Exists(Path.Combine(requested, PendingMarker)))
            {
                // An interrupted install can still have files open. A retry in
                // a new folder leaves those files and any user documents in place.
                target += "-" + Guid.NewGuid().ToString("N");
            }
            if (!CreateDirectoryW(target, IntPtr.Zero))
            {
                const int alreadyExists = 183;
                int error = Marshal.GetLastWin32Error();
                if (error != alreadyExists || !System.IO.Directory.Exists(target)
                    || !String.Equals(target, requested, StringComparison.OrdinalIgnoreCase))
                    throw new Win32Exception(error, "Windows no permitió reservar la carpeta " + DisplayPath(target) + ".");
                ValidateDestination(target);
                fresh = false;
                return target;
            }
            try
            {
                using (new FileStream(Path.Combine(target, PendingMarker), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            }
            catch
            {
                try { System.IO.Directory.Delete(target, false); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            fresh = true;
            return target;
        }

        static void ValidateDestination(string target)
        {
            NoLinks(target);
            if (File.Exists(target)) throw new IOException("El destino es un archivo. Seleccione una carpeta nueva.");
            if (!System.IO.Directory.Exists(target)) return;
            CheckTree(target);
            string marker = Path.Combine(target, Marker);
            if (!File.Exists(marker) || new FileInfo(marker).Length > 32768)
                throw new IOException("La carpeta ya existe y no es una instalación reconocida de PDF Modder. Elija una carpeta nueva; sus archivos se conservarán.");
            var saved = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(marker, Encoding.UTF8));
            if (saved == null || !saved.ContainsKey("application_id") || !AppId.Equals(saved["application_id"] as string))
                throw new IOException("La carpeta no tiene un identificador válido de PDF Modder. Elija una carpeta nueva.");
        }

        static string Relative(string name)
        {
            if (!name.StartsWith("PDFModder/", StringComparison.Ordinal) || name.IndexOf('\\') >= 0)
                throw new IOException("Ruta inválida en el paquete: " + name);
            string relative = name.Substring(10);
            foreach (string part in relative.Split('/'))
            {
                if (String.IsNullOrEmpty(part) || part == "." || part == ".." || part != part.TrimEnd(' ', '.') ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", RegexOptions.IgnoreCase))
                    throw new IOException("Nombre de archivo no permitido en el paquete: " + name);
            }
            return relative.Replace('/', Path.DirectorySeparatorChar);
        }

        static Dictionary<string, ExpectedFile> Manifest()
        {
            var files = new Dictionary<string, ExpectedFile>(StringComparer.OrdinalIgnoreCase);
            using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("PDFModderPayload.tsv"))
            {
                if (resource == null) throw new IOException("Falta el inventario de archivos del instalador.");
                using (var reader = new StreamReader(resource, Encoding.UTF8, true))
                {
                    string row;
                    while ((row = reader.ReadLine()) != null)
                    {
                        string[] parts = row.Split('\t'); long size;
                        if (parts.Length != 3 || !Regex.IsMatch(parts[0], "^[0-9a-f]{64}$") ||
                            !Int64.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out size) || size > 1073741824)
                            throw new IOException("El inventario está dañado.");
                        files.Add(parts[2], new ExpectedFile { Hash = parts[0], Size = size, Relative = Relative(parts[2]) });
                    }
                }
            }
            foreach (string required in Critical)
                if (!files.ContainsKey("PDFModder/" + required)) throw new IOException("Falta una dependencia obligatoria: " + required);
            return files;
        }

        static string Hash(string path)
        {
            using (var stream = File.OpenRead(path))
                return Hash(stream, null);
        }

        static string Hash(Stream stream, Action<int> counted)
        {
            using (var algorithm = SHA256.Create())
            {
                if (counted == null)
                    return BitConverter.ToString(algorithm.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
                byte[] buffer = new byte[131072]; int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    algorithm.TransformBlock(buffer, 0, read, buffer, 0);
                    counted(read);
                }
                algorithm.TransformFinalBlock(buffer, 0, 0);
                return BitConverter.ToString(algorithm.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        static void VerifyWrittenFile(FileStream file, ExpectedFile expected, Action<int> counted)
        {
            // Flush and read the actual staged bytes through the handle we own.
            // Reopening by name would allow another process to lock it between writing and verification.
            file.Flush(true);
            file.Position = 0;
            if (!Hash(file, counted).Equals(expected.Hash, StringComparison.Ordinal))
                throw new IOException("La comprobación SHA-256 ha fallado: " + expected.Relative + ". No se ha instalado el paquete.");
        }

        static void WriteFileManifest(string directory)
        {
            Dictionary<string, ExpectedFile> expected = Manifest();
            var names = new List<string>(expected.Keys);
            names.Sort(StringComparer.Ordinal);
            var content = new StringBuilder();
            foreach (string name in names)
            {
                ExpectedFile file = expected[name];
                string relative = name.Substring("PDFModder/".Length);
                content.Append(file.Hash).Append('\t')
                    .Append(file.Size.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(relative).Append('\n');
            }
            WriteInstallMetadata(Path.Combine(directory, FileManifest), FileMode.CreateNew, content.ToString());
        }

        static void WriteInstallMetadata(string path, FileMode mode, string text)
        {
            NoLinks(path);
            byte[] content = Encoding.UTF8.GetBytes(text);
            using (var stream = new FileStream(path, mode, FileAccess.Write, FileShare.None))
            {
                stream.Write(content, 0, content.Length);
                stream.Flush(true);
            }
        }

        static void PreparePayload(string directory, bool fresh, Action<int, string> progress, Result result, FileAccessRetry access)
        {
            progress(-1, "Comprobando el inventario del paquete…");
            Extract(directory, progress, result, access);
            progress(-1, "Validando la instalación y su inventario de archivos…");
            WriteFileManifest(directory);
            CheckTree(directory);
            string marker = new JavaScriptSerializer().Serialize(new { application_id = AppId, version = Version,
                installer_revision = InstallerRevision, installed_utc = DateTime.UtcNow.ToString("o"), verified_files = result.files });
            string pending = Path.Combine(directory, PendingMarker), final = Path.Combine(directory, Marker);
            WriteInstallMetadata(pending, fresh ? FileMode.Truncate : FileMode.CreateNew, marker);
            // Publish only the small marker. Open handles on the directory or
            // on executables in it need not allow a directory rename.
            access.Run("publicar el marcador de instalación", final, () => File.Move(pending, final));
        }

        static string Quoted(string value)
        {
            return "\"" + value + "\"";
        }

        static bool SameLocation(string left, string right)
        {
            try
            {
                return Absolute(left).Equals(Absolute(right), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        // Published installer versions use strict major.minor.patch SemVer.
        // Ambiguous, partial or prerelease labels are kept rather than guessed.
        static bool StableVersion(string value, out System.Version version)
        {
            version = null;
            return value != null && Regex.IsMatch(value, @"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant) &&
                System.Version.TryParse(value, out version);
        }

        static bool OlderVersion(string value, out System.Version version)
        {
            System.Version current;
            return StableVersion(value, out version) && StableVersion(Version, out current) && version < current;
        }

        static string IndependentPreviousPath(string requested, string target)
        {
            string directory = Absolute(requested), destination = Absolute(target);
            if (SameLocation(directory, destination) || Inside(directory, destination) || Inside(destination, directory))
                throw new IOException("La nueva instalación debe estar en una carpeta independiente de la anterior.");
            return directory;
        }

        static PreviousInstallation Previous(string requested, string target)
        {
            string directory = IndependentPreviousPath(requested, target);
            CheckTree(directory);
            string marker = Path.Combine(directory, Marker), manifest = Path.Combine(directory, FileManifest);
            if (!File.Exists(marker) || new FileInfo(marker).Length > 32768 || !File.Exists(manifest) || new FileInfo(manifest).Length > 67108864)
                throw new IOException("La copia anterior no tiene marcador e inventario válidos; se conserva.");
            var data = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(marker, Encoding.UTF8));
            object id, savedVersion; System.Version previousVersion;
            if (data == null || !data.TryGetValue("application_id", out id) || !AppId.Equals(id as string) ||
                !data.TryGetValue("version", out savedVersion) || !OlderVersion(savedVersion as string, out previousVersion))
                throw new IOException("La copia indicada no es una versión anterior reconocida de PDF Modder; se conserva.");
            string uninstaller = Path.Combine(directory, "Desinstalar.exe"), expectedHash = null;
            long expectedSize = -1;
            using (var reader = new StreamReader(manifest, Encoding.UTF8, true))
            {
                string row; int count = 0;
                while ((row = reader.ReadLine()) != null)
                {
                    if (++count > 200000) throw new IOException("El inventario anterior contiene demasiados archivos.");
                    string[] parts = row.Split('\t');
                    if (parts.Length != 3) throw new IOException("El inventario anterior está dañado.");
                    if (!parts[2].Equals("Desinstalar.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    if (expectedHash != null || !Regex.IsMatch(parts[0], "^[0-9a-f]{64}$") ||
                        !Int64.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out expectedSize))
                        throw new IOException("La identidad del desinstalador anterior no es verificable.");
                    expectedHash = parts[0];
                }
            }
            if (expectedHash == null || !File.Exists(uninstaller) || new FileInfo(uninstaller).Length != expectedSize ||
                !Hash(uninstaller).Equals(expectedHash, StringComparison.Ordinal))
                throw new IOException("El desinstalador anterior fue modificado o falta. La copia anterior se conserva.");
            return new PreviousInstallation { Directory = directory, Version = savedVersion as string, UninstallerHash = expectedHash };
        }

        internal static List<PreviousInstallation> DiscoverPreviousInstallations(
            string target, string explicitPrevious, Result result)
        {
            var found = new List<PreviousInstallation>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!String.IsNullOrEmpty(explicitPrevious))
            {
                string directory = IndependentPreviousPath(explicitPrevious, target);
                seen.Add(directory);
                try { found.Add(Previous(directory, target)); }
                catch (Exception ex)
                {
                    if (result == null) throw;
                    result.warnings.Add("Se conservó PDF Modder en " + directory + " porque no se pudo verificar para retirarlo. " + ex.Message);
                }
            }
            try
            {
                using (RegistryKey root = UserRegistryRoot.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall", false))
                {
                    if (root != null) foreach (string name in root.GetSubKeyNames())
                    {
                        if (!name.StartsWith("PDFModder-", StringComparison.OrdinalIgnoreCase)) continue;
                        try
                        {
                            using (RegistryKey key = root.OpenSubKey(name, false))
                            {
                                if (key == null || !AppId.Equals(Convert.ToString(key.GetValue("PDFModderApplicationId", null)))) continue;
                                string directory = Absolute(Convert.ToString(key.GetValue("InstallLocation", null)));
                                if (seen.Contains(directory)) continue;
                                PreviousInstallation previous = Previous(directory, target);
                                if (!previous.Version.Equals(Convert.ToString(key.GetValue("DisplayVersion", null)), StringComparison.Ordinal)) continue;
                                if (seen.Add(previous.Directory)) found.Add(previous);
                            }
                        }
                        catch (Exception) { /* Unrecognized entries are never acted on. */ }
                    }
                }
            }
            catch (Exception) { /* Discovery failure never authorizes broader cleanup. */ }
            try
            {
                // Only this application's default parent is searched, one level deep.
                // Names (including .copia-* names) never establish ownership.
                string parent = Absolute(PreviousInstallationsRoot); NoLinks(parent);
                if (System.IO.Directory.Exists(parent)) foreach (string directory in System.IO.Directory.GetDirectories(parent))
                {
                    try
                    {
                        if (seen.Contains(Absolute(directory)) || !File.Exists(Path.Combine(directory, Marker))) continue;
                        PreviousInstallation previous = Previous(directory, target);
                        if (seen.Add(previous.Directory)) found.Add(previous);
                    }
                    catch (Exception) { /* Foreign, modified, current and newer copies are kept. */ }
                }
            }
            catch (Exception) { /* An inaccessible parent is left untouched. */ }
            found.Sort(delegate(PreviousInstallation left, PreviousInstallation right) {
                int order = new System.Version(right.Version).CompareTo(new System.Version(left.Version));
                return order == 0 ? StringComparer.OrdinalIgnoreCase.Compare(left.Directory, right.Directory) : order;
            });
            return found;
        }

        internal static string DiscoverPrevious(string target)
        {
            List<PreviousInstallation> previous = DiscoverPreviousInstallations(target, null, null);
            return previous.Count == 0 ? null : previous[0].Directory;
        }

        static Dictionary<string, long> CaptureOwnedFileSizes(PreviousInstallation previous)
        {
            var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (string row in File.ReadAllLines(Path.Combine(previous.Directory, FileManifest), Encoding.UTF8))
            {
                string[] parts = row.Split('\t');
                if (parts.Length != 3 || String.IsNullOrWhiteSpace(parts[2]) || Path.IsPathRooted(parts[2]) ||
                    parts[2].IndexOf('\\') >= 0 || parts[2].IndexOf(':') >= 0) continue;
                bool valid = true;
                foreach (string part in parts[2].Split('/')) if (part == "" || part == "." || part == "..") valid = false;
                if (!valid) continue;
                string path = Path.GetFullPath(Path.Combine(previous.Directory, parts[2].Replace('/', Path.DirectorySeparatorChar)));
                if (!Inside(path, previous.Directory)) continue;
                NoLinks(path);
                if (File.Exists(path)) sizes[path] = new FileInfo(path).Length;
            }
            foreach (string name in new[] { Marker, FileManifest })
            {
                string path = Path.Combine(previous.Directory, name);
                if (File.Exists(path)) sizes[path] = new FileInfo(path).Length;
            }
            return sizes;
        }

        static void AccountRemovedFiles(Dictionary<string, long> before, Result result)
        {
            if (before == null) return;
            foreach (KeyValuePair<string, long> item in before)
            {
                try
                {
                    NoLinks(item.Key);
                    if (!File.Exists(item.Key) && !System.IO.Directory.Exists(item.Key) && Int64.MaxValue - result.reclaimed_bytes >= item.Value)
                        result.reclaimed_bytes += item.Value;
                }
                catch (Exception) { /* Uncertain bytes are not claimed as recovered. */ }
            }
        }

        internal static void CleanupCachedInstallers(Result result)
        {
            try
            {
                string folder = Absolute(UpdateCacheRoot); NoLinks(folder);
                if (!System.IO.Directory.Exists(folder)) return;
                foreach (string path in System.IO.Directory.GetFiles(folder, "PDFModder-v*-Instalar.exe", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        Match match = Regex.Match(Path.GetFileName(path), @"\APDFModder-v(?<version>[0-9.]+)-Instalar\.exe\z", RegexOptions.CultureInvariant);
                        System.Version version;
                        if (!match.Success || !OlderVersion(match.Groups["version"].Value, out version) || SameLocation(path, Application.ExecutablePath)) continue;
                        NoLinks(path);
                        var information = new FileInfo(path);
                        if ((information.Attributes & (FileAttributes.ReadOnly | FileAttributes.Directory)) != 0) continue;
                        // A matching filename alone never authorizes deletion. Require the
                        // original Windows installer product, title and matching PE version.
                        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                        {
                            if (stream.Length < 64 || stream.ReadByte() != 'M' || stream.ReadByte() != 'Z') continue;
                            FileVersionInfo metadata = FileVersionInfo.GetVersionInfo(path);
                            if (!"PDF Modder".Equals(metadata.ProductName, StringComparison.Ordinal) ||
                                !("Instalar PDF Modder " + match.Groups["version"].Value).Equals(metadata.FileDescription, StringComparison.Ordinal) ||
                                metadata.FileMajorPart != version.Major || metadata.FileMinorPart != version.Minor || metadata.FileBuildPart != version.Build ||
                                metadata.ProductMajorPart != version.Major || metadata.ProductMinorPart != version.Minor || metadata.ProductBuildPart != version.Build) continue;
                        }
                        long size = information.Length;
                        NoLinks(path); File.Delete(path);
                        result.cached_installers_removed++;
                        if (Int64.MaxValue - result.reclaimed_bytes >= size) result.reclaimed_bytes += size;
                    }
                    catch (Exception ex) { result.warnings.Add("Se conservó un instalador anterior en " + path + ": " + ex.Message); }
                }
            }
            catch (Exception ex) { result.warnings.Add("No se limpió la caché de instaladores anteriores: " + ex.Message); }
        }

        static void WaitForPrevious(Options options, PreviousInstallation previous)
        {
            if (options.PreviousPid == 0)
            {
                // Older updaters have no PID handoff. Request an ordinary close
                // only for this exact installed instance; never terminate it.
                foreach (Process process in Process.GetProcessesByName("PDFModder"))
                {
                    using (process)
                    {
                        try
                        {
                            string executable = process.MainModule == null ? null : process.MainModule.FileName;
                            if (executable == null || !SameLocation(executable, Path.Combine(previous.Directory, "PDFModder.exe"))) continue;
                            if (!process.CloseMainWindow() || !process.WaitForExit(30000))
                                throw new IOException("Cierre la versión anterior de PDF Modder para poder retirarla.");
                        }
                        catch (InvalidOperationException) { }
                    }
                }
                return;
            }
            try
            {
                using (Process process = Process.GetProcessById(options.PreviousPid))
                {
                    string executable = process.MainModule == null ? null : process.MainModule.FileName;
                    if (executable == null || !SameLocation(executable, Path.Combine(previous.Directory, "PDFModder.exe")))
                        throw new IOException("El proceso anterior no corresponde a la instalación indicada. No se ha retirado nada.");
                    if (!process.WaitForExit(30000))
                        throw new IOException("La versión anterior de PDF Modder seguía abierta tras 30 segundos.");
                }
            }
            catch (ArgumentException) { /* The application has already closed. */ }
            catch (InvalidOperationException) { /* The process exited while being inspected. */ }
        }

        static void RetirePrevious(PreviousInstallation previous, string installed, Result result, Action<int, string> progress)
        {
            if (previous == null) return;
            progress(-1, "Comprobando y retirando PDF Modder " + previous.Version + "; se conservan sus documentos y archivos modificados…");
            if (result.previous_directory == null) { result.previous_directory = previous.Directory; result.previous_version = previous.Version; }
            Dictionary<string, long> before = null;
            string report = null;
            try
            {
                PreviousInstallation rechecked = Previous(previous.Directory, installed);
                if (!previous.UninstallerHash.Equals(rechecked.UninstallerHash, StringComparison.Ordinal))
                    throw new IOException("El desinstalador anterior cambió durante la instalación.");
                before = CaptureOwnedFileSizes(rechecked);
                progress(-1, "Retirando PDF Modder " + previous.Version + "; esperando su informe final de retirada…");
                string folder = Absolute(UpdateCacheRoot);
                NoLinks(folder); System.IO.Directory.CreateDirectory(folder);
                report = Path.Combine(folder, "retirada-" + Guid.NewGuid().ToString("N") + ".json");
                result.uninstall_report = report;
                var start = new ProcessStartInfo(Path.Combine(previous.Directory, "Desinstalar.exe"),
                    "--silent --dir " + Quoted(previous.Directory) + " --report " + Quoted(report))
                    { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
                using (Process process = Process.Start(start))
                {
                    if (process == null || !process.WaitForExit(30000) || process.ExitCode != 0)
                        throw new IOException("No se pudo iniciar la retirada de la versión anterior.");
                }
                // The old uninstaller relaunches itself outside its installation.
                // Its completed JSON report, not the launcher's exit, proves removal.
                var watch = Stopwatch.StartNew(); Dictionary<string, object> data = null;
                while (watch.Elapsed.TotalSeconds < 120)
                {
                    try
                    {
                        if (File.Exists(report) && new FileInfo(report).Length > 0)
                        {
                            data = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(report, Encoding.UTF8));
                            if (data != null && data.ContainsKey("ok")) break;
                        }
                    }
                    catch (IOException) { }
                    catch (ArgumentException) { }
                    System.Threading.Thread.Sleep(100);
                }
                if (data == null || !data.ContainsKey("ok") || !(data["ok"] is bool) || !(bool)data["ok"])
                    throw new IOException(data != null && data.ContainsKey("error") ? Convert.ToString(data["error"]) : "No se recibió el informe final de retirada.");
                result.previous_removed = true;
                result.removed_installations++;
                if (!result.removed_versions.Contains(previous.Version)) result.removed_versions.Add(previous.Version);
                if (data.ContainsKey("preserved") && Convert.ToInt32(data["preserved"], CultureInfo.InvariantCulture) > 0)
                    result.warnings.Add("Se retiró la versión anterior y se conservaron documentos o archivos modificados en " + previous.Directory + ".");
                if (data.ContainsKey("warnings"))
                {
                    var warnings = data["warnings"] as System.Collections.IEnumerable;
                    if (warnings != null) foreach (object warning in warnings) result.warnings.Add(Convert.ToString(warning));
                }
            }
            catch (Exception ex)
            {
                result.warnings.Add("La nueva versión está instalada. La retirada de " + previous.Version + " no terminó: " + ex.Message + " Revise " + (report ?? previous.Directory) + ".");
            }
            finally { AccountRemovedFiles(before, result); }
        }

        static void CleanupBackupRegistration(PreviousInstallation previous, string installed, Result result)
        {
            string path = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PDFModder-" + previous.Version;
            try
            {
                using (RegistryKey key = UserRegistryRoot.OpenSubKey(path, false))
                {
                    if (key == null || !AppId.Equals(Convert.ToString(key.GetValue("PDFModderApplicationId", null))) ||
                        !previous.Version.Equals(Convert.ToString(key.GetValue("DisplayVersion", null)), StringComparison.Ordinal) ||
                        !SameLocation(Convert.ToString(key.GetValue("InstallLocation", null)), installed)) return;
                    // An older installation moved aside from this exact destination
                    // leaves its registration pointing at the newly installed copy.
                    // Remove it only when both that command and the new marker agree.
                    string expected = Quoted(Path.Combine(installed, "Desinstalar.exe")) + " --dir " + Quoted(installed);
                    string marker = Path.Combine(installed, Marker); NoLinks(marker);
                    var current = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(marker, Encoding.UTF8));
                    object application, version;
                    if (!expected.Equals(Convert.ToString(key.GetValue("UninstallString", null)), StringComparison.OrdinalIgnoreCase) ||
                        current == null || !current.TryGetValue("application_id", out application) || !AppId.Equals(application as string) ||
                        !current.TryGetValue("version", out version) || !Version.Equals(version as string, StringComparison.Ordinal))
                        throw new IOException("La entrada antigua cambió o no se pudo confirmar la nueva instalación.");
                }
                UserRegistryRoot.DeleteSubKeyTree(path, false);
            }
            catch (Exception ex) { result.warnings.Add("Se conservó una entrada de desinstalación antigua de " + previous.Version + ": " + ex.Message); }
        }

        internal static void CleanupPreviousInstallations(Options options, List<PreviousInstallation> previousInstallations,
            string installed, Result result, bool installationRegistered, bool associationsRegistered, Action<int, string> progress)
        {
            if (!options.RemovePrevious) return;
            if (installationRegistered && associationsRegistered)
            {
                if (result.backup != null)
                {
                    try { previousInstallations.Add(Previous(DisplayPath(result.backup), installed)); }
                    catch (Exception) { /* Same/newer versions and unverified backups are retained. */ }
                }
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (PreviousInstallation previous in previousInstallations)
                {
                    if (!visited.Add(previous.Directory)) continue;
                    if (SameLocation(previous.Directory, options.PreviousDirectory))
                    {
                        try
                        {
                            progress(-1, "Esperando a que termine PDF Modder " + previous.Version + "…");
                            WaitForPrevious(options, previous);
                        }
                        catch (Exception ex)
                        {
                            result.warnings.Add("La nueva versión está instalada. Se conservó PDF Modder " + previous.Version + ". " + ex.Message);
                            continue;
                        }
                    }
                    int removed = result.removed_installations;
                    RetirePrevious(previous, installed, result, progress);
                    if (result.removed_installations > removed && result.backup != null && SameLocation(previous.Directory, DisplayPath(result.backup)))
                        CleanupBackupRegistration(previous, installed, result);
                }
                progress(-1, "Comprobando y retirando instaladores anteriores de la caché…");
                CleanupCachedInstallers(result);
                if (result.backup != null && !System.IO.Directory.Exists(result.backup)) result.backup = null;
            }
            else if (previousInstallations.Count > 0)
            {
                result.previous_directory = previousInstallations[0].Directory; result.previous_version = previousInstallations[0].Version;
                result.warnings.Add("Se conservaron las versiones anteriores porque no se completó el registro de la nueva instalación en Windows.");
            }
        }

        static int EstimatedSize(string target)
        {
            long bytes = 0;
            foreach (ExpectedFile file in Manifest().Values)
            {
                if (Int64.MaxValue - bytes < file.Size) return Int32.MaxValue;
                bytes += file.Size;
            }
            foreach (string generated in new[] { Marker, FileManifest })
            {
                string path = Path.Combine(target, generated);
                if (File.Exists(path) && Int64.MaxValue - bytes >= new FileInfo(path).Length)
                    bytes += new FileInfo(path).Length;
            }
            long kibibytes = (bytes + 1023L) / 1024L;
            return kibibytes > Int32.MaxValue ? Int32.MaxValue : (int)kibibytes;
        }

        static bool RegisterInstallation(string target, Result result)
        {
            try
            {
                string exe = Path.Combine(target, "PDFModder.exe");
                string uninstaller = Path.Combine(target, "Desinstalar.exe");
                if (!File.Exists(exe) || !File.Exists(uninstaller))
                    throw new IOException("Falta el ejecutable principal o el desinstalador.");

                bool existed;
                using (RegistryKey existing = UserRegistryRoot.OpenSubKey(UninstallRegistryPath, false))
                {
                    existed = existing != null;
                    if (existing != null)
                    {
                        string previous = Convert.ToString(existing.GetValue("InstallLocation", null));
                        string previousId = Convert.ToString(existing.GetValue("PDFModderApplicationId", null));
                        if (!AppId.Equals(previousId, StringComparison.Ordinal) || !SameLocation(previous, target))
                        {
                            result.warnings.Add("La aplicación está instalada, pero no se modificó una entrada de desinstalación que no pertenece a esta copia: " + previous);
                            return false;
                        }
                    }
                }

                using (RegistryKey key = UserRegistryRoot.CreateSubKey(UninstallRegistryPath, RegistryKeyPermissionCheck.ReadWriteSubTree))
                {
                    if (key == null) throw new IOException("Windows no permitió crear la entrada de desinstalación.");
                    string current = Convert.ToString(key.GetValue("InstallLocation", null));
                    string currentId = Convert.ToString(key.GetValue("PDFModderApplicationId", null));
                    if ((existed && (!AppId.Equals(currentId, StringComparison.Ordinal) || !SameLocation(current, target))) ||
                        (!String.IsNullOrEmpty(current) && !SameLocation(current, target)))
                    {
                        result.warnings.Add("La aplicación está instalada, pero no se modificó una entrada de desinstalación que apunta a otra carpeta: " + current);
                        return false;
                    }
                    key.SetValue("DisplayName", "PDF Modder " + Version, RegistryValueKind.String);
                    key.SetValue("DisplayVersion", Version, RegistryValueKind.String);
                    key.SetValue("Publisher", "S.A.T. AGROLEVANTE", RegistryValueKind.String);
                    key.SetValue("InstallLocation", target, RegistryValueKind.String);
                    key.SetValue("DisplayIcon", Quoted(exe) + ",0", RegistryValueKind.String);
                    key.SetValue("UninstallString", Quoted(uninstaller) + " --dir " + Quoted(target), RegistryValueKind.String);
                    key.SetValue("QuietUninstallString", Quoted(uninstaller) + " --dir " + Quoted(target) + " --silent", RegistryValueKind.String);
                    key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    key.SetValue("EstimatedSize", EstimatedSize(target), RegistryValueKind.DWord);
                    key.SetValue("PDFModderApplicationId", AppId, RegistryValueKind.String);
                    key.SetValue("InstallerRevision", InstallerRevision, RegistryValueKind.DWord);
                }
                return true;
            }
            catch (Exception ex)
            {
                result.warnings.Add("La aplicación está instalada, pero Windows no pudo registrar la desinstalación: " + ex.Message);
                return false;
            }
        }

        static RegistryKey AssociationKey(string path)
        {
            RegistryKey key = UserRegistryRoot.CreateSubKey(path, RegistryKeyPermissionCheck.ReadWriteSubTree);
            if (key == null) throw new IOException("Windows no permitió crear el registro de PDF Modder: " + path);
            return key;
        }

        static void RequireRegistryString(string path, string name, string expected)
        {
            using (RegistryKey key = UserRegistryRoot.OpenSubKey(path, false))
                if (key == null || key.GetValueKind(name) != RegistryValueKind.String ||
                    !String.Equals(key.GetValue(name, null) as string, expected, StringComparison.Ordinal))
                    throw new IOException("Windows no conservó el registro de PDF Modder: " + path);
        }

        static void RequireShellOwner(string path)
        {
            using (RegistryKey key = UserRegistryRoot.OpenSubKey(path, false))
                if (key != null && !String.Equals(key.GetValue("PDFModderApplicationId", null) as string,
                                                   AppId, StringComparison.Ordinal))
                    throw new IOException("Existe un registro ajeno con el identificador de una acción de PDF Modder.");
        }

        sealed class ShellRegistrySnapshot
        {
            internal sealed class Value
            {
                internal object Data;
                internal RegistryValueKind Kind;
            }
            internal readonly Dictionary<string, Value> Values = new Dictionary<string, Value>(StringComparer.OrdinalIgnoreCase);
            internal readonly Dictionary<string, ShellRegistrySnapshot> Children = new Dictionary<string, ShellRegistrySnapshot>(StringComparer.OrdinalIgnoreCase);

            internal static ShellRegistrySnapshot Read(string path)
            {
                using (RegistryKey key = UserRegistryRoot.OpenSubKey(path, false))
                {
                    if (key == null) return null;
                    var saved = new ShellRegistrySnapshot();
                    foreach (string name in key.GetValueNames())
                        saved.Values.Add(name, new Value { Kind = key.GetValueKind(name),
                            Data = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) });
                    foreach (string name in key.GetSubKeyNames()) saved.Children.Add(name, Read(path + "\\" + name));
                    return saved;
                }
            }

            static bool SameValue(object first, object second)
            {
                Array left = first as Array, right = second as Array;
                if (left == null || right == null) return Object.Equals(first, second);
                if (left.Length != right.Length) return false;
                for (int index = 0; index < left.Length; index++)
                    if (!Object.Equals(left.GetValue(index), right.GetValue(index))) return false;
                return true;
            }

            internal static bool Same(ShellRegistrySnapshot first, ShellRegistrySnapshot second)
            {
                if (first == null || second == null) return first == second;
                if (first.Values.Count != second.Values.Count || first.Children.Count != second.Children.Count) return false;
                foreach (var value in first.Values)
                {
                    Value other;
                    if (!second.Values.TryGetValue(value.Key, out other) || value.Value.Kind != other.Kind ||
                        !SameValue(value.Value.Data, other.Data)) return false;
                }
                foreach (var child in first.Children)
                {
                    ShellRegistrySnapshot other;
                    if (!second.Children.TryGetValue(child.Key, out other) || !Same(child.Value, other)) return false;
                }
                return true;
            }

            internal static void Restore(string path, ShellRegistrySnapshot saved)
            {
                ShellRegistrySnapshot current = Read(path);
                if (Same(current, saved)) return;
                if (saved == null) { UserRegistryRoot.DeleteSubKeyTree(path, false); return; }
                using (RegistryKey key = AssociationKey(path))
                {
                    foreach (string name in key.GetValueNames()) if (!saved.Values.ContainsKey(name)) key.DeleteValue(name, false);
                    foreach (var value in saved.Values) key.SetValue(value.Key, value.Value.Data, value.Value.Kind);
                    foreach (string name in key.GetSubKeyNames()) if (!saved.Children.ContainsKey(name)) key.DeleteSubKeyTree(name, false);
                }
                foreach (var child in saved.Children) Restore(path + "\\" + child.Key, child.Value);
            }
        }

        static void RegisterShellClass(string clsid, string target, string server)
        {
            string path = @"Software\Classes\CLSID\" + clsid;
            using (RegistryKey key = AssociationKey(path))
            {
                key.SetValue("", "PDF Modder: acciones del Explorador", RegistryValueKind.String);
                key.SetValue("PDFModderApplicationId", AppId, RegistryValueKind.String);
                key.SetValue("PDFModderInstallRoot", target, RegistryValueKind.String);
            }
            using (RegistryKey key = AssociationKey(path + @"\LocalServer32"))
                key.SetValue("", server, RegistryValueKind.String);
            RequireRegistryString(path + @"\LocalServer32", "", server);
        }

        static void RegisterShellVerb(string extension, string name, string label,
                                      string clsid, string target, string icon)
        {
            string path = @"Software\Classes\SystemFileAssociations\" + extension + @"\shell\" + name;
            using (RegistryKey key = AssociationKey(path))
            {
                key.SetValue("MUIVerb", label, RegistryValueKind.String);
                key.SetValue("Icon", icon, RegistryValueKind.String);
                key.SetValue("MultiSelectModel", "Player", RegistryValueKind.String);
                key.SetValue("PDFModderApplicationId", AppId, RegistryValueKind.String);
                key.SetValue("PDFModderInstallRoot", target, RegistryValueKind.String);
            }
            using (RegistryKey key = AssociationKey(path + @"\command"))
            {
                key.SetValue("", "", RegistryValueKind.String);
                key.SetValue("DelegateExecute", clsid, RegistryValueKind.String);
            }
            RequireRegistryString(path, "MUIVerb", label);
            RequireRegistryString(path, "MultiSelectModel", "Player");
            RequireRegistryString(path + @"\command", "DelegateExecute", clsid);
        }

        static void RegisterPrintShellVerb(string target, string exe, string icon)
        {
            string path = @"Software\Classes\SystemFileAssociations\.pdf\shell\PDFModder.Print";
            string command = Quoted(exe) + " --print \"%1\"";
            using (RegistryKey key = AssociationKey(path))
            {
                key.SetValue("MUIVerb", "Imprimir", RegistryValueKind.String);
                key.SetValue("Icon", icon, RegistryValueKind.String);
                key.SetValue("MultiSelectModel", "Single", RegistryValueKind.String);
                key.SetValue("PDFModderApplicationId", AppId, RegistryValueKind.String);
                key.SetValue("PDFModderInstallRoot", target, RegistryValueKind.String);
            }
            using (RegistryKey key = AssociationKey(path + @"\command"))
            {
                key.DeleteValue("DelegateExecute", false);
                key.SetValue("", command, RegistryValueKind.String);
            }
            RequireRegistryString(path, "MUIVerb", "Imprimir");
            RequireRegistryString(path, "MultiSelectModel", "Single");
            RequireRegistryString(path + @"\command", "", command);
        }

        internal static bool RegisterShellActions(string target, Result result)
        {
            bool changed = false;
            var snapshots = new Dictionary<string, ShellRegistrySnapshot>(StringComparer.OrdinalIgnoreCase);
            try
            {
                target = Absolute(target);
                string helper = Path.Combine(target, "PDFModderShellActions.exe");
                string exe = Path.Combine(target, "PDFModder.exe");
                if (!File.Exists(helper) || !File.Exists(exe))
                    throw new IOException("Falta el componente del menú contextual de Windows.");
                string[] extensions = { ".doc", ".docx", ".pdf" };
                foreach (string extension in extensions)
                    snapshots.Add(@"Software\Classes\SystemFileAssociations\" + extension + @"\shell\" +
                        (extension == ".pdf" ? "PDFModder.CombinePdf" : "PDFModder.ConvertToPdf"), null);
                snapshots.Add(@"Software\Classes\SystemFileAssociations\.pdf\shell\PDFModder.Print", null);
                snapshots.Add(@"Software\Classes\CLSID\" + ShellConvertClsid, null);
                snapshots.Add(@"Software\Classes\CLSID\" + ShellCombineClsid, null);
                var paths = new List<string>(snapshots.Keys);
                foreach (string path in paths) RequireShellOwner(path);
                foreach (string path in paths) snapshots[path] = ShellRegistrySnapshot.Read(path);
                changed = true;
                string server = Quoted(helper) + " --com-server";
                RegisterShellClass(ShellConvertClsid, target, server);
                RegisterShellClass(ShellCombineClsid, target, server);
                string icon = Quoted(exe) + ",0";
                RegisterShellVerb(".doc", "PDFModder.ConvertToPdf", "Convertir a PDF", ShellConvertClsid, target, icon);
                RegisterShellVerb(".docx", "PDFModder.ConvertToPdf", "Convertir a PDF", ShellConvertClsid, target, icon);
                RegisterShellVerb(".pdf", "PDFModder.CombinePdf", "Combinar archivos PDF", ShellCombineClsid, target, icon);
                RegisterPrintShellVerb(target, exe, icon);
                return true;
            }
            catch (Exception exception)
            {
                result.warnings.Add("La aplicación está instalada, pero Windows no pudo registrar sus menús contextuales: " + exception.Message);
                if (changed)
                    foreach (var snapshot in snapshots)
                    {
                        try
                        {
                            RequireShellOwner(snapshot.Key);
                            ShellRegistrySnapshot.Restore(snapshot.Key, snapshot.Value);
                        }
                        catch (Exception rollback)
                        {
                            result.warnings.Add("No se pudo restaurar un menú contextual anterior; se conservará la instalación anterior: " + rollback.Message);
                        }
                    }
                return false;
            }
            finally
            {
                if (changed)
                {
                    try { SHChangeNotify(ShellAssociationChanged, 0, IntPtr.Zero, IntPtr.Zero); }
                    catch (Exception exception) { result.warnings.Add("No se pudo actualizar el menú contextual: " + exception.Message); }
                }
            }
        }

        internal static bool RegisterPdfAssociations(string target, Result result)
        {
            bool changed = false;
            try
            {
                string exe = Path.Combine(Absolute(target), "PDFModder.exe");
                if (!File.Exists(exe)) throw new IOException("Falta el ejecutable principal para registrar la apertura de PDF.");
                string command = Quoted(exe) + " \"%1\"";
                string icon = Quoted(exe) + ",0";
                using (RegistryKey key = AssociationKey(DocumentRegistryPath))
                {
                    changed = true;
                    key.SetValue("", "Documento PDF de PDF Modder", RegistryValueKind.String);
                    key.SetValue("FriendlyTypeName", "Documento PDF de PDF Modder", RegistryValueKind.String);
                }
                using (RegistryKey key = AssociationKey(DocumentRegistryPath + @"\DefaultIcon"))
                    key.SetValue("", icon, RegistryValueKind.String);
                using (RegistryKey key = AssociationKey(DocumentRegistryPath + @"\shell\open\command"))
                    key.SetValue("", command, RegistryValueKind.String);
                using (RegistryKey key = AssociationKey(OpenWithRegistryPath))
                    key.SetValue(DocumentProgId, "", RegistryValueKind.String);

                using (RegistryKey key = AssociationKey(CapabilitiesRegistryPath))
                {
                    key.SetValue("ApplicationName", "PDF Modder", RegistryValueKind.String);
                    key.SetValue("ApplicationDescription", "Abrir y editar documentos PDF con PDF Modder.", RegistryValueKind.String);
                    key.SetValue("ApplicationIcon", icon, RegistryValueKind.String);
                    key.SetValue("PDFModderApplicationId", AppId, RegistryValueKind.String);
                }
                using (RegistryKey key = AssociationKey(CapabilitiesRegistryPath + @"\FileAssociations"))
                    key.SetValue(".pdf", DocumentProgId, RegistryValueKind.String);
                using (RegistryKey key = AssociationKey(RegisteredApplicationsRegistryPath))
                    key.SetValue("PDF Modder", CapabilitiesRegistryPath, RegistryValueKind.String);

                // Refresh the legacy Applications ProgID too: an existing UserChoice
                // may refer to it even after its original version has been removed.
                using (RegistryKey key = AssociationKey(ApplicationRegistryPath))
                    key.SetValue("FriendlyAppName", "PDF Modder", RegistryValueKind.String);
                using (RegistryKey key = AssociationKey(ApplicationRegistryPath + @"\SupportedTypes"))
                    key.SetValue(".pdf", "", RegistryValueKind.String);
                using (RegistryKey key = AssociationKey(ApplicationRegistryPath + @"\DefaultIcon"))
                    key.SetValue("", icon, RegistryValueKind.String);
                using (RegistryKey key = AssociationKey(ApplicationRegistryPath + @"\shell\open\command"))
                    key.SetValue("", command, RegistryValueKind.String);

                RequireRegistryString(DocumentRegistryPath + @"\shell\open\command", "", command);
                RequireRegistryString(DocumentRegistryPath + @"\DefaultIcon", "", icon);
                RequireRegistryString(OpenWithRegistryPath, DocumentProgId, "");
                RequireRegistryString(CapabilitiesRegistryPath, "ApplicationName", "PDF Modder");
                RequireRegistryString(CapabilitiesRegistryPath, "ApplicationDescription", "Abrir y editar documentos PDF con PDF Modder.");
                RequireRegistryString(CapabilitiesRegistryPath, "ApplicationIcon", icon);
                RequireRegistryString(CapabilitiesRegistryPath, "PDFModderApplicationId", AppId);
                RequireRegistryString(CapabilitiesRegistryPath + @"\FileAssociations", ".pdf", DocumentProgId);
                RequireRegistryString(RegisteredApplicationsRegistryPath, "PDF Modder", CapabilitiesRegistryPath);
                RequireRegistryString(ApplicationRegistryPath, "FriendlyAppName", "PDF Modder");
                RequireRegistryString(ApplicationRegistryPath + @"\SupportedTypes", ".pdf", "");
                RequireRegistryString(ApplicationRegistryPath + @"\DefaultIcon", "", icon);
                RequireRegistryString(ApplicationRegistryPath + @"\shell\open\command", "", command);
                // Register availability only. Windows owns .pdf UserChoice and the
                // user's default-app decision; neither is written by this installer.
                return true;
            }
            catch (Exception ex)
            {
                result.warnings.Add("La aplicación está instalada, pero Windows no pudo completar el registro para abrir PDF: " + ex.Message);
                return false;
            }
            finally
            {
                if (changed)
                {
                    try { SHChangeNotify(ShellAssociationChanged, 0, IntPtr.Zero, IntPtr.Zero); }
                    catch (Exception ex) { result.warnings.Add("No se pudo notificar a Windows el cambio de asociaciones: " + ex.Message); }
                }
            }
        }

        static void Extract(string staging, Action<int, string> progress, Result result, FileAccessRetry access)
        {
            Dictionary<string, ExpectedFile> expected = Manifest();
            // Both copying and the independent SHA-256 read of the written files
            // contribute measured bytes. Decimal keeps even a large manifest safe.
            decimal totalBytes = 0, copiedBytes = 0, verifiedBytes = 0;
            foreach (ExpectedFile file in expected.Values) totalBytes += file.Size;
            var updates = Stopwatch.StartNew();
            Action<bool> reportBytes = delegate(bool force)
            {
                if (!force && updates.ElapsedMilliseconds < 100) return;
                int percent = totalBytes == 0 ? 0 : (int)Math.Min(99m, (copiedBytes + verifiedBytes) * 100m / (totalBytes * 2m));
                progress(percent, "Copiando y comprobando archivos: " + result.files + " de " + expected.Count + "." +
                    "\r\nCopiados: " + (copiedBytes / 1048576m).ToString("N1", CultureInfo.CurrentCulture) + " de " +
                    (totalBytes / 1048576m).ToString("N1", CultureInfo.CurrentCulture) + " MiB; leídos para comprobar SHA-256: " +
                    (verifiedBytes / 1048576m).ToString("N1", CultureInfo.CurrentCulture) + " MiB.");
                updates.Restart();
            };
            reportBytes(true);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("PDFModderPayload.zip"))
            {
                if (resource == null) throw new IOException("Falta el contenido del instalador.");
                using (var zip = new ZipArchive(resource, ZipArchiveMode.Read, false))
                {
                    // Give other processes time to finish inspecting the uninstaller while the rest is extracted.
                    foreach (ZipArchiveEntry entry in zip.Entries.OrderBy(entry =>
                        !entry.FullName.Equals("PDFModder/Desinstalar.exe", StringComparison.OrdinalIgnoreCase)))
                    {
                        ExpectedFile file;
                        if (!expected.TryGetValue(entry.FullName, out file) || !seen.Add(entry.FullName) || entry.Length != file.Size)
                            throw new IOException("Archivo inesperado, repetido o incompleto: " + entry.FullName);
                        string destination = Path.GetFullPath(Path.Combine(staging, file.Relative));
                        if (!Inside(destination, staging)) throw new IOException("El archivo sale de la carpeta de instalación.");
                        NoLinks(destination);
                        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(destination));
                        using (Stream input = entry.Open())
                        using (var output = access.Run<FileStream>("crear el archivo", destination,
                            () => new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)))
                        {
                            byte[] buffer = new byte[131072]; int read; long count = 0;
                            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                count += read;
                                if (count > file.Size) throw new IOException("Tamaño incorrecto: " + entry.FullName);
                                output.Write(buffer, 0, read);
                                copiedBytes += read; reportBytes(false);
                            }
                            if (count != file.Size) throw new IOException("Archivo incompleto: " + entry.FullName);
                            VerifyWrittenFile(output, file, delegate(int bytes) { verifiedBytes += bytes; reportBytes(false); });
                        }
                        result.files++;
                        reportBytes(false);
                    }
                }
            }
            if (seen.Count != expected.Count) throw new IOException("El paquete no contiene todos los archivos del inventario.");
            reportBytes(true);
            foreach (string required in Critical)
                if (!File.Exists(Path.Combine(staging, required.Replace('/', '\\')))) throw new IOException("Falta la dependencia " + required);
        }

        static void CreateShortcut(string path, string executable, string workingDirectory,
            string description, string icon, string arguments)
        {
            object shell = null, link = null;
            try
            {
                NoLinks(path);
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
                link = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                if (File.Exists(path))
                {
                    string previous = Convert.ToString(link.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, link, null));
                    if (!String.Equals(previous, executable, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Ya existe un acceso directo que apunta a otra copia: " + path);
                }
                link.GetType().InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, new object[] { executable });
                link.GetType().InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link, new object[] { workingDirectory });
                link.GetType().InvokeMember("Description", BindingFlags.SetProperty, null, link, new object[] { description });
                link.GetType().InvokeMember("IconLocation", BindingFlags.SetProperty, null, link, new object[] { icon + ",0" });
                link.GetType().InvokeMember("Arguments", BindingFlags.SetProperty, null, link, new object[] { arguments ?? "" });
                link.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
            }
            finally
            {
                if (link != null && Marshal.IsComObject(link)) Marshal.FinalReleaseComObject(link);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            }
        }

        static void Shortcut(string target, Result result)
        {
            try
            {
                string exe = Path.Combine(target, "PDFModder.exe");
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PDF Modder 1.7.0.lnk");
                CreateShortcut(path, exe, target, "PDF Modder " + Version, exe, null);
            }
            catch (Exception ex) { result.warnings.Add("El programa está instalado, pero no se creó el acceso directo del escritorio: " + ex.Message); }
        }

        static void StartMenuShortcuts(string target, Result result)
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "PDF Modder " + Version);
            string exe = Path.Combine(target, "PDFModder.exe");
            string uninstaller = Path.Combine(target, "Desinstalar.exe");
            try
            {
                NoLinks(folder);
                System.IO.Directory.CreateDirectory(folder);
                CreateShortcut(Path.Combine(folder, "PDF Modder " + Version + ".lnk"), exe, target,
                    "PDF Modder " + Version, exe, null);
            }
            catch (Exception ex) { result.warnings.Add("El programa está instalado, pero no se creó su acceso directo del menú Inicio: " + ex.Message); }
            try
            {
                NoLinks(folder);
                System.IO.Directory.CreateDirectory(folder);
                CreateShortcut(Path.Combine(folder, "Desinstalar PDF Modder " + Version + ".lnk"), uninstaller, target,
                    "Desinstalar PDF Modder " + Version, exe, "--dir " + Quoted(target));
            }
            catch (Exception ex) { result.warnings.Add("El programa está instalado, pero no se creó el acceso directo de desinstalación del menú Inicio: " + ex.Message); }
        }

        // Progress is -1 for phases without measurable work, 0..99 for measured
        // copy/verification bytes. The UI reaches 100 only after the final report.
        internal static Result Run(Options options, Action<int, string> progress)
        {
            string mutexName;
            using (var user = System.Security.Principal.WindowsIdentity.GetCurrent())
                mutexName = @"Local\PDFModder.Install." + user.User.Value;
            using (var gate = new System.Threading.Mutex(false, mutexName))
            {
                try
                {
                    if (!gate.WaitOne(0)) return new Result { error = "Ya hay una instalación de PDF Modder en curso." };
                }
                catch (System.Threading.AbandonedMutexException) { /* The abandoned mutex is now ours. */ }
                try { return Install(options, progress); }
                finally { gate.ReleaseMutex(); }
            }
        }

        static Result Install(Options options, Action<int, string> progress)
        {
            var result = new Result(); var watch = Stopwatch.StartNew();
            string staging = null, parent = null, incomplete = null;
            var access = new FileAccessRetry(progress, 5000);
            try
            {
                progress(-1, "Comprobando la carpeta de destino…");
                string target = Extended(Absolute(options.Directory)); result.directory = DisplayPath(target);
                NoLinks(target);
                if (!String.IsNullOrEmpty(options.PreviousDirectory))
                    IndependentPreviousPath(options.PreviousDirectory, result.directory);
                parent = Path.GetDirectoryName(target);
                System.IO.Directory.CreateDirectory(parent);
                NoLinks(parent);
                bool fresh;
                target = ReserveFreshDestination(target, out fresh);
                result.directory = DisplayPath(target);
                if (fresh)
                {
                    incomplete = target;
                    PreparePayload(target, true, progress, result, access);
                    incomplete = null;
                }
                else
                {
                    staging = Path.Combine(parent, ".pdfmodder-stage-" + Guid.NewGuid().ToString("N"));
                    System.IO.Directory.CreateDirectory(staging);
                    PreparePayload(staging, false, progress, result, access);
                    // Recheck immediately before moving; only a recognized installation can be backed up.
                    progress(-1, "Activando la instalación comprobada y conservando la copia anterior…");
                    ValidateDestination(target);
                    if (System.IO.Directory.Exists(target))
                    {
                        string backup = target + ".copia-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                        if (!Inside(backup, parent)) throw new IOException("Ruta de copia inválida.");
                        access.Run("mover la instalación existente a su copia", target, delegate {
                            ValidateDestination(target);
                            System.IO.Directory.Move(target, backup);
                        });
                        result.backup = backup;
                    }
                    try
                    {
                        var activation = new FileAccessRetry(progress, 30000);
                        activation.Run("activar la instalación comprobada", staging, delegate {
                            NoLinks(staging);
                            NoLinks(target);
                            System.IO.Directory.Move(staging, target);
                        });
                        staging = null;
                    }
                    catch
                    {
                        if (result.backup != null && !System.IO.Directory.Exists(target))
                        { CheckTree(result.backup); System.IO.Directory.Move(result.backup, target); result.backup = null; }
                        throw;
                    }
                }
                result.ok = true;
                string installed = DisplayPath(target);
                progress(-1, "Registrando PDF Modder y sus asociaciones en Windows…");
                bool installationRegistered = RegisterInstallation(installed, result);
                bool associationsRegistered = RegisterPdfAssociations(installed, result);
                if (!RegisterShellActions(installed, result)) associationsRegistered = false;
                progress(-1, "Creando los accesos directos de PDF Modder…");
                StartMenuShortcuts(installed, result);
                if (options.Shortcut) Shortcut(installed, result);
                if (options.RemovePrevious)
                {
                    if (installationRegistered && associationsRegistered)
                    {
                        try
                        {
                            progress(-1, "Comprobando las instalaciones anteriores para retirarlas…");
                            var previousInstallations = DiscoverPreviousInstallations(installed, options.PreviousDirectory, result);
                            CleanupPreviousInstallations(options, previousInstallations, installed, result, true, true, progress);
                        }
                        catch (Exception ex)
                        {
                            result.warnings.Add("La nueva versión está instalada. No se pudo completar la limpieza de versiones anteriores. " + ex.Message);
                        }
                    }
                    else
                        result.warnings.Add("Se conservaron las versiones anteriores porque no se completó el registro de la nueva instalación en Windows.");
                }
                if (options.Launch)
                {
                    progress(-1, "Abriendo la nueva versión de PDF Modder…");
                    try { Process.Start(new ProcessStartInfo(Path.Combine(installed, "PDFModder.exe")) { WorkingDirectory = installed, UseShellExecute = false }); }
                    catch (Exception ex) { result.warnings.Add("Instalado, pero no se pudo abrir automáticamente: " + ex.Message); }
                }
            }
            catch (Exception ex) { result.ok = false; result.error = ex.Message; result.diagnostic = ex.ToString(); }
            finally
            {
                if (incomplete != null)
                    result.warnings.Add("La instalación incompleta se conservó en " + DisplayPath(incomplete) + ". Puedes volver a ejecutar el instalador.");
                if (staging != null && System.IO.Directory.Exists(staging))
                {
                    progress(-1, "Limpiando los archivos temporales de la instalación…");
                    try
                    {
                        string full = Path.GetFullPath(staging);
                        if (parent == null || !Inside(full, parent) || !Path.GetFileName(full).StartsWith(".pdfmodder-stage-", StringComparison.Ordinal))
                            throw new IOException("Ruta temporal inesperada.");
                        new FileAccessRetry(progress, 2000).Run("limpiar la carpeta temporal", full, delegate {
                            if (!System.IO.Directory.Exists(full)) return;
                            CheckTree(full);
                            System.IO.Directory.Delete(full, true);
                        });
                    }
                    catch (Exception ex) { result.warnings.Add("Se conservó la carpeta temporal " + staging + ": " + ex.Message); }
                }
                result.elapsed_seconds = Math.Round(watch.Elapsed.TotalSeconds, 3);
                result.backup = DisplayPath(result.backup);
            }
            return result;
        }

        internal static FileStream ReserveReport(Options options)
        {
            if (options.Report == null) return null;
            string report = Absolute(options.Report), target = Absolute(options.Directory);
            if (Inside(report, target) || report.Equals(target, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Guarde el informe fuera de la carpeta de instalación.");
            NoLinks(report);
            System.IO.Directory.CreateDirectory(Extended(Path.GetDirectoryName(report)));
            return new FileStream(Extended(report), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        }

        internal static void WriteReport(FileStream stream, Result result)
        {
            if (stream == null) return;
            byte[] bytes = new UTF8Encoding(false).GetBytes(new JavaScriptSerializer().Serialize(result));
            stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
        }
    }

    internal sealed class InstallerWindow : Form
    {
        readonly TextBox pathBox = new TextBox { Dock = DockStyle.Fill, Name = "destinationPath" };
        readonly CheckBox shortcutCheck = new CheckBox { Text = "Crear acceso directo en el escritorio", Checked = true, AutoSize = true, Name = "createShortcut" };
        readonly CheckBox launchCheck = new CheckBox { Text = "Abrir PDF Modder al terminar", Checked = false, AutoSize = true, Name = "launchApplication" };
        readonly CheckBox removePreviousCheck = new CheckBox { Text = "Retirar versiones e instaladores anteriores tras instalar correctamente", Checked = true, AutoSize = true, Name = "removePreviousVersion" };
        readonly Button installButton = new Button { Text = "Instalar", AutoSize = true, Name = "installButton" };
        readonly Button closeButton = new Button { Text = "Cancelar", AutoSize = true, Name = "closeButton" };
        readonly Button reportButton = new Button { Text = "Abrir informe", AutoSize = true, Name = "openReportButton", Visible = false };
        readonly Button browseButton = new Button { Text = "Elegir…", AutoSize = true };
        readonly ProgressBar progress = new ProgressBar { Dock = DockStyle.Fill, Name = "installationProgress" };
        readonly TextBox status = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None,
            BackColor = SystemColors.Control, ScrollBars = ScrollBars.Vertical, Name = "installationStatus" };
        readonly Options options;
        readonly System.Windows.Forms.Timer successCloseTimer = new System.Windows.Forms.Timer { Interval = 3000 };
        bool busy, automaticPending;
        internal int ExitCode { get; private set; }

        internal InstallerWindow(Options initial)
        {
            options = initial; pathBox.Text = options.Directory; shortcutCheck.Checked = options.Shortcut;
            // An automatic update checks previous installations after activating the new version.
            if (!options.Update && options.PreviousDirectory == null) options.PreviousDirectory = Installer.DiscoverPrevious(options.Directory);
            removePreviousCheck.Checked = options.RemovePrevious;
            launchCheck.Checked = options.Update ? options.Launch : options.PreviousDirectory != null;
            Text = options.Update ? "Actualizar PDF Modder 1.7.0" : "Instalar PDF Modder 1.7.0"; Font = new Font("Segoe UI", 10F);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { }
            AutoScaleMode = AutoScaleMode.Dpi; StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(710, 440); MinimumSize = new Size(640, 460); MaximizeBox = false;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(24), ColumnCount = 1, RowCount = 11 };
            for (int i = 0; i < 11; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles[8] = new RowStyle(SizeType.Percent, 100);
            layout.Controls.Add(new Label { Text = "PDF Modder 1.7.0", AutoSize = true, Font = new Font("Segoe UI", 19F, FontStyle.Bold), Margin = new Padding(0, 0, 0, 12) }, 0, 0);
            layout.Controls.Add(new Label { Text = "Instala el editor completo y comprueba todos sus archivos.\nNo necesita Python ni conexión a Internet.", AutoSize = true, Margin = new Padding(0, 0, 0, 16) }, 0, 1);
            layout.Controls.Add(new Label { Text = "Carpeta de instalación", AutoSize = true }, 0, 2);
            var pathLine = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
            pathLine.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); pathLine.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pathLine.Controls.Add(pathBox, 0, 0); pathLine.Controls.Add(browseButton, 1, 0); layout.Controls.Add(pathLine, 0, 3);
            layout.Controls.Add(shortcutCheck, 0, 4); layout.Controls.Add(launchCheck, 0, 5);
            layout.Controls.Add(removePreviousCheck, 0, 6);
            layout.Controls.Add(progress, 0, 7); layout.Controls.Add(status, 0, 8);
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
            buttons.Controls.Add(closeButton); buttons.Controls.Add(installButton); buttons.Controls.Add(reportButton);
            layout.Controls.Add(buttons, 0, 9);
            Controls.Add(layout); AcceptButton = installButton; CancelButton = closeButton;
            status.Text = options.PreviousDirectory == null ? "Tus PDF y preferencias se conservan. No se ha detectado una instalación anterior reconocida." :
                "Copia anterior: " + options.PreviousDirectory + "\r\nSe retirarán todas las versiones e instaladores anteriores verificados después de instalar correctamente; se conservan sus PDF y archivos modificados.";
            closeButton.Click += delegate { Close(); };
            reportButton.Click += ShowReport;
            successCloseTimer.Tick += delegate { successCloseTimer.Stop(); Close(); };
            Disposed += delegate { successCloseTimer.Dispose(); };
            FormClosing += delegate(object sender, FormClosingEventArgs e) { if (busy || automaticPending) e.Cancel = true; };
            browseButton.Click += delegate
            {
                using (var chooser = new FolderBrowserDialog { Description = "Seleccione la carpeta PADRE. Se creará una subcarpeta PDFModder-1.7.0." })
                    if (chooser.ShowDialog(this) == DialogResult.OK) pathBox.Text = Path.Combine(chooser.SelectedPath, "PDFModder-1.7.0");
            };
            installButton.Click += StartInstall;
            if (options.Update)
            {
                automaticPending = true; ExitCode = 1; ControlBox = false;
                pathBox.Enabled = browseButton.Enabled = shortcutCheck.Enabled = launchCheck.Enabled = removePreviousCheck.Enabled = false;
                installButton.Visible = false; closeButton.Enabled = false; closeButton.Text = "Cerrar";
                AcceptButton = null; progress.Style = ProgressBarStyle.Marquee; progress.MarqueeAnimationSpeed = 30;
                status.Text = "Preparando la actualización. Tus PDF y preferencias se conservan…";
                Shown += delegate
                {
                    BeginInvoke(new MethodInvoker(delegate
                    {
                        automaticPending = false; StartInstall(this, EventArgs.Empty);
                    }));
                };
            }
        }

        void ShowProgress(int percent, string message)
        {
            if (percent < 0)
            {
                progress.Style = ProgressBarStyle.Marquee; progress.MarqueeAnimationSpeed = 30;
            }
            else
            {
                progress.Style = ProgressBarStyle.Continuous; progress.MarqueeAnimationSpeed = 0;
                progress.Value = Math.Max(progress.Value, Math.Min(99, percent));
            }
            status.Text = message;
        }

        void ShowReport(object sender, EventArgs e)
        {
            try
            {
                string report = Installer.Absolute(options.Report);
                Installer.NoLinks(report);
                if (!File.Exists(report)) throw new FileNotFoundException("El archivo del informe ya no está disponible.");
                var open = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                    "\"" + report + "\"") { UseShellExecute = false };
                using (Process.Start(open)) { }
            }
            catch (Exception ex)
            {
                status.AppendText("\r\nNo se pudo abrir el informe. " + ex.Message);
            }
        }

        void StartInstall(object sender, EventArgs e)
        {
            if (busy) return;
            options.Directory = pathBox.Text; options.Shortcut = shortcutCheck.Checked; options.Launch = launchCheck.Checked;
            options.RemovePrevious = removePreviousCheck.Checked;
            reportButton.Visible = false;
            busy = true; pathBox.Enabled = browseButton.Enabled = shortcutCheck.Enabled = launchCheck.Enabled = removePreviousCheck.Enabled = installButton.Enabled = closeButton.Enabled = false;
            ControlBox = false; progress.Value = 0; progress.Style = ProgressBarStyle.Marquee; progress.MarqueeAnimationSpeed = 30;
            status.ForeColor = SystemColors.ControlText; status.Text = options.Update ? "Preparando la actualización…" : "Preparando la instalación…";
            var worker = new BackgroundWorker { WorkerReportsProgress = true };
            worker.DoWork += delegate(object s, DoWorkEventArgs args)
            {
                using (FileStream report = Installer.ReserveReport(options))
                {
                    Result result = Installer.Run(options, delegate(int percent, string message) { worker.ReportProgress(percent, message); });
                    worker.ReportProgress(-1, "Guardando el informe final de la instalación…");
                    Installer.WriteReport(report, result); args.Result = result;
                }
            };
            worker.ProgressChanged += delegate(object s, ProgressChangedEventArgs args) { ShowProgress(args.ProgressPercentage, (string)args.UserState); };
            worker.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs args)
            {
                busy = false; ControlBox = true; closeButton.Enabled = true; closeButton.Text = "Cerrar";
                progress.Style = ProgressBarStyle.Continuous; progress.MarqueeAnimationSpeed = 0;
                Result result = args.Error == null ? args.Result as Result : new Result { error = args.Error.Message };
                ExitCode = result != null && result.ok && String.IsNullOrEmpty(result.error) ? 0 : 1;
                if (ExitCode == 0)
                {
                    status.Text = "Instalación terminada: " + result.files + " archivos comprobados.\r\n" + result.directory;
                    if (result.removed_installations > 0) status.Text += "\r\nVersiones retiradas: " + String.Join(", ", result.removed_versions) + " (" + result.removed_installations + " instalaciones).";
                    if (result.reclaimed_bytes > 0) status.Text += "\r\nEspacio recuperado: " + (result.reclaimed_bytes / 1048576.0).ToString("N1", CultureInfo.CurrentCulture) + " MiB.";
                    if (result.backup != null) status.Text += "\r\nCopia anterior: " + result.backup;
                    if (result.warnings.Count > 0) status.Text += "\r\n" + String.Join("\r\n", result.warnings);
                    installButton.Text = "Instalado";
                }
                else
                {
                    status.ForeColor = Color.Firebrick; status.Text = "No se ha completado la instalación. " + (result == null ? "Error desconocido." : result.error);
                    if (!options.Update)
                    {
                        pathBox.Enabled = browseButton.Enabled = shortcutCheck.Enabled = launchCheck.Enabled = installButton.Enabled = true;
                        removePreviousCheck.Enabled = true;
                    }
                    if (result != null && result.warnings.Count > 0) status.Text += "\r\n" + String.Join("\r\n", result.warnings);
                }
                if (options.Report != null && args.Error == null)
                {
                    status.Text += "\r\nInforme: " + options.Report;
                    reportButton.Visible = ExitCode != 0;
                }
                if (ExitCode == 0) ShowSuccessfulCompletion();
                worker.Dispose();
            };
            // Paint the initial state before the worker can start discovery or wait
            // for the application that handed off this automatic update.
            Update();
            worker.RunWorkerAsync();
        }

        void ShowSuccessfulCompletion()
        {
            // Called only after payload verification, cleanup and the final
            // report have completed successfully. Errors keep the window open.
            if (ExitCode != 0) return;
            progress.Value = 100; status.ForeColor = Color.DarkGreen;
            status.Text = "Instalación completada correctamente. Esta ventana se cerrará automáticamente.\r\n\r\n" + status.Text;
            status.SelectionStart = 0; status.SelectionLength = 0; status.ScrollToCaret();
            successCloseTimer.Start();
        }
    }

    internal static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            // Set before constructing Options: even Path.Combine can cache
            // the .NET Framework compatibility switches for the process.
            AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
            AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
            bool silent = Array.IndexOf(args, "--silent") >= 0;
            try
            {
                Options options = Options.Parse(args);
                if (options.Silent)
                {
                    using (FileStream report = Installer.ReserveReport(options))
                    {
                        Result result = Installer.Run(options, delegate { });
                        Installer.WriteReport(report, result);
                        return result.ok ? 0 : 1;
                    }
                }
                Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
                using (var window = new InstallerWindow(options))
                {
                    Application.Run(window); return window.ExitCode;
                }
            }
            catch (Exception ex)
            {
                if (!silent) MessageBox.Show("No se ha completado la instalación.\n" + ex.Message, "PDF Modder 1.7.0", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }
}
