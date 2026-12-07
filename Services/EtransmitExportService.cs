using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using ElementCoordinateExtractor.Models;
using Microsoft.Win32;

namespace ElementCoordinateExtractor.Services
{
    /// <summary>An AutoCAD installation (2025 or later) found on this machine.</summary>
    public class AcadInstallation
    {
        public int Year { get; set; }
        public string ProductName { get; set; } = string.Empty;
        public string CoreConsolePath { get; set; } = string.Empty;

        /// <summary>Registry release key, e.g. "R26.0".</summary>
        public string Release { get; set; } = string.Empty;

        /// <summary>Product keys sharing this install folder, e.g. "ACAD-A101:409" (AutoCAD), "ACAD-A100:409" (Civil 3D).</summary>
        public List<string> ProductKeys { get; set; } = new List<string>();

        public string DisplayName => $"{ProductName}";
    }

    /// <summary>A Revit View/Sheet Set (only its sheets), or "all sheets" when <see cref="SheetIds"/> is null.</summary>
    public class EtransmitSheetSet
    {
        public const string AllSheetsName = "<All sheets>";

        public string Name { get; set; } = string.Empty;
        public HashSet<ElementId>? SheetIds { get; set; }

        public bool IsAllSheets => SheetIds == null;

        public override string ToString() => IsAllSheets ? Name : $"{Name} ({SheetIds!.Count})";
    }

    /// <summary>
    /// Exports sheets to DWG (Revit API) and hands the eTransmit work to AutoCAD Core Console.
    /// </summary>
    public static class EtransmitExportService
    {
        public const int MinAcadYear = 2025;
        public const string WorkerDllName = "MscTools.AcadEtransmit.dll";
        public const string WorkerCommandName = "MSCTOOLS_ETRANSMIT";
        public const string JobEnvironmentVariable = "MSCTOOLS_ETX_JOB";

        /// <summary>
        /// Folder where the installer puts the AutoCAD DLL. Users do not need to add it to Trusted Locations:
        /// the add-in trusts it in a dedicated AutoCAD profile (see <see cref="AcadProfileService"/>).
        /// </summary>
        public static string InstalledWorkerFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MscTools", "AutoCAD", "Etransmit");

        /// <summary>
        /// Finds the AutoCAD DLL: install folder → next to MscTool.dll. Returns null when not found.
        /// </summary>
        public static string? FindWorkerDll()
        {
            var candidates = new List<string> { Path.Combine(InstalledWorkerFolder, WorkerDllName) };

            string? addinDir = Path.GetDirectoryName(typeof(EtransmitExportService).Assembly.Location);
            if (!string.IsNullOrEmpty(addinDir))
            {
                candidates.Add(Path.Combine(addinDir, WorkerDllName));
            }

            return candidates.FirstOrDefault(File.Exists);
        }

        /// <summary>Locations searched for the DLL, to tell the user when it is missing.</summary>
        public static string DescribeWorkerSearchLocations()
        {
            string? addinDir = Path.GetDirectoryName(typeof(EtransmitExportService).Assembly.Location);
            return Path.Combine(InstalledWorkerFolder, WorkerDllName)
                   + (string.IsNullOrEmpty(addinDir) ? string.Empty : "\n" + Path.Combine(addinDir, WorkerDllName));
        }

        public static string LogFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MscTools", "EtransmitExport", "Logs");

        // ------------------------------------------------------------------
        // Revit: project data
        // ------------------------------------------------------------------

        /// <summary>
        /// Key identifying the project for saved naming templates:
        /// workshared model → central file path; otherwise → .rvt path; unsaved → title.
        /// </summary>
        public static string GetProjectKey(Document doc)
        {
            if (doc.IsWorkshared && !doc.IsDetached)
            {
                ModelPath? central = doc.GetWorksharingCentralModelPath();
                if (central != null)
                {
                    string centralPath = ModelPathUtils.ConvertModelPathToUserVisiblePath(central);
                    if (!string.IsNullOrWhiteSpace(centralPath)) return centralPath;
                }
            }

            if (!string.IsNullOrWhiteSpace(doc.PathName)) return doc.PathName;
            return doc.Title;
        }

        public static List<string> GetExportSetupNames(Document doc)
        {
            return BaseExportOptions.GetPredefinedSetupNames(doc)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        public static List<ViewSheet> GetPrintableSheets(Document doc)
        {
            return new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSheet))
                .Cast<ViewSheet>()
                .Where(s => !s.IsPlaceholder && s.CanBePrinted)
                .OrderBy(s => s.SheetNumber, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        /// <summary>View/Sheet Sets saved in the project (Print / Export dialogs). Views that are not sheets are ignored.</summary>
        public static List<EtransmitSheetSet> GetSheetSets(Document doc)
        {
            var result = new List<EtransmitSheetSet>();
            foreach (ViewSheetSet set in new FilteredElementCollector(doc).OfClass(typeof(ViewSheetSet)).Cast<ViewSheetSet>())
            {
                var ids = new HashSet<ElementId>();
                foreach (View view in set.Views)
                {
                    if (view is ViewSheet) ids.Add(view.Id);
                }
                result.Add(new EtransmitSheetSet { Name = set.Name, SheetIds = ids });
            }
            return result.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        /// <summary>
        /// Saves the sheets as a View/Sheet Set in the project (creates it, or replaces the sheets of an existing set with the same name).
        /// Must run in a Revit API context; opens its own transaction.
        /// </summary>
        public static void SaveSheetSet(Document doc, string name, ICollection<ElementId> sheetIds)
        {
            var viewSet = new ViewSet();
            foreach (ElementId id in sheetIds)
            {
                if (doc.GetElement(id) is ViewSheet sheet) viewSet.Insert(sheet);
            }
            if (viewSet.IsEmpty)
            {
                throw new InvalidOperationException("No sheet to save in the sheet set.");
            }

            ViewSheetSet? existing = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSheetSet))
                .Cast<ViewSheetSet>()
                .FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.CurrentCultureIgnoreCase));

            using var transaction = new Transaction(doc, "MscTools: Save sheet set");
            transaction.Start();
            try
            {
                PrintManager printManager = doc.PrintManager;
                printManager.PrintRange = PrintRange.Select; // ViewSheetSetting is only available for "selected views/sheets"
                ViewSheetSetting setting = printManager.ViewSheetSetting;

                if (existing != null)
                {
                    setting.CurrentViewSheetSet = existing;
                    var currentIds = new HashSet<ElementId>(existing.Views.Cast<View>().Select(v => v.Id));
                    var newIds = new HashSet<ElementId>(viewSet.Cast<View>().Select(v => v.Id));
                    if (!currentIds.SetEquals(newIds))
                    {
                        setting.CurrentViewSheetSet.Views = viewSet;
                        if (!setting.Save()) throw new InvalidOperationException($"Revit could not save sheet set '{name}'.");
                    }
                }
                else
                {
                    setting.CurrentViewSheetSet = setting.InSession;
                    setting.CurrentViewSheetSet.Views = viewSet;
                    if (!setting.SaveAs(name)) throw new InvalidOperationException($"Revit could not create sheet set '{name}'.");
                }

                transaction.Commit();
            }
            catch
            {
                if (transaction.HasStarted() && !transaction.HasEnded()) transaction.RollBack();
                throw;
            }
        }

        public static string GetCurrentRevision(ViewSheet sheet)
        {
            return sheet.get_Parameter(BuiltInParameter.SHEET_CURRENT_REVISION)?.AsString() ?? string.Empty;
        }

        /// <summary>
        /// Reads all parameter values (as text) of an element. Call in a Revit API context (when the window opens);
        /// afterwards the window computes file names from these cached values only, without calling the Revit API.
        /// </summary>
        public static Dictionary<string, string> GetParameterValues(Element? element)
        {
            var values = new Dictionary<string, string>(StringComparer.CurrentCulture);
            if (element == null) return values;

            foreach (Parameter p in element.Parameters)
            {
                string? name = p.Definition?.Name;
                if (string.IsNullOrWhiteSpace(name) || values.ContainsKey(name)) continue;

                string text = string.Empty;
                if (p.HasValue)
                {
                    text = (p.StorageType == StorageType.String ? p.AsString() : p.AsValueString()) ?? string.Empty;
                }
                values[name] = text;
            }
            return values;
        }

        // ------------------------------------------------------------------
        // File naming
        // ------------------------------------------------------------------

        /// <summary>Value of one name part (empty when the parameter does not exist or has no value).</summary>
        public static string GetPartValue(
            EtransmitNamePart part,
            IReadOnlyDictionary<string, string> sheetValues,
            IReadOnlyDictionary<string, string> projectValues)
        {
            switch (part.Source)
            {
                case EtransmitNamePartSource.Text:
                    return part.Value ?? string.Empty;
                case EtransmitNamePartSource.Project:
                    return projectValues.TryGetValue(part.Value ?? string.Empty, out var pv) ? pv ?? string.Empty : string.Empty;
                default:
                    return sheetValues.TryGetValue(part.Value ?? string.Empty, out var sv) ? sv ?? string.Empty : string.Empty;
            }
        }

        /// <summary>
        /// Builds the file name from the parts: Prefix + value + Suffix, joined by each part's Separator.
        /// Parts with an empty value are skipped entirely. An empty result falls back to <paramref name="fallback"/> (sheet number).
        /// </summary>
        public static string ResolveFileName(
            IEnumerable<EtransmitNamePart> parts,
            IReadOnlyDictionary<string, string> sheetValues,
            IReadOnlyDictionary<string, string> projectValues,
            string fallback)
        {
            var pieces = new List<(string Text, string Separator)>();
            foreach (var part in parts ?? Enumerable.Empty<EtransmitNamePart>())
            {
                string value = GetPartValue(part, sheetValues, projectValues);
                if (string.IsNullOrWhiteSpace(value)) continue;
                pieces.Add(((part.Prefix ?? string.Empty) + value + (part.Suffix ?? string.Empty), part.Separator ?? string.Empty));
            }

            var sb = new StringBuilder();
            for (int i = 0; i < pieces.Count; i++)
            {
                sb.Append(pieces[i].Text);
                if (i < pieces.Count - 1) sb.Append(pieces[i].Separator);
            }

            string safe = SanitizeFileName(sb.ToString());
            return string.IsNullOrWhiteSpace(safe) ? SanitizeFileName(fallback) : safe;
        }

        public static string SanitizeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
            {
                sb.Append(invalid.Contains(c) ? '_' : c);
            }
            return sb.ToString().Trim().TrimEnd('.');
        }

        // ------------------------------------------------------------------
        // Revit: DWG export
        // ------------------------------------------------------------------

        /// <summary>
        /// Exports one sheet to DWG into its own folder, using a DWG export setup from the project.
        /// MergedViews = true corresponds to UNCHECKING "Export views on sheets and links as external references"
        /// (drawing without xrefs). If xrefs remain, the AutoCAD DLL binds them.
        /// </summary>
        public static string ExportSheetToDwg(Document doc, ViewSheet sheet, string exportSetupName, string folder, string fileBaseName)
        {
            DWGExportOptions? options = DWGExportOptions.GetPredefinedOptions(doc, exportSetupName);
            if (options == null)
            {
                throw new InvalidOperationException($"DWG export setup '{exportSetupName}' was not found in the project.");
            }
            options.MergedViews = true;

            Directory.CreateDirectory(folder);
            bool ok = doc.Export(folder, fileBaseName, new List<ElementId> { sheet.Id }, options);
            if (!ok)
            {
                throw new InvalidOperationException($"Revit reported that the DWG export failed for sheet {sheet.SheetNumber}.");
            }

            string expected = Path.Combine(folder, fileBaseName + ".dwg");
            if (File.Exists(expected)) return expected;

            // In case Revit appended a suffix to the file name
            var dwgs = Directory.GetFiles(folder, "*.dwg");
            if (dwgs.Length == 1)
            {
                File.Move(dwgs[0], expected);
                return expected;
            }

            throw new FileNotFoundException(
                $"DWG file not found after exporting sheet {sheet.SheetNumber} ({dwgs.Length} .dwg files found).", expected);
        }

        // ------------------------------------------------------------------
        // AutoCAD
        // ------------------------------------------------------------------

        /// <summary>Finds AutoCAD installations (2025 or later) via registry HKLM\SOFTWARE\Autodesk\AutoCAD\R*\ACAD-*:*\AcadLocation.</summary>
        public static List<AcadInstallation> FindAcadInstallations()
        {
            var result = new List<AcadInstallation>();
            using RegistryKey? root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Autodesk\AutoCAD");
            if (root == null) return result;

            foreach (string release in root.GetSubKeyNames())
            {
                using RegistryKey? releaseKey = root.OpenSubKey(release);
                if (releaseKey == null) continue;

                foreach (string productKeyName in releaseKey.GetSubKeyNames())
                {
                    using RegistryKey? productKey = releaseKey.OpenSubKey(productKeyName);
                    string? location = productKey?.GetValue("AcadLocation") as string;
                    string productName = productKey?.GetValue("ProductName") as string ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(location)) continue;

                    string exe = Path.Combine(location, "accoreconsole.exe");
                    if (!File.Exists(exe)) continue;

                    var match = Regex.Match(productName, @"20\d\d");
                    if (!match.Success || !int.TryParse(match.Value, out int year) || year < MinAcadYear) continue;

                    // Several products (AutoCAD, Civil 3D...) can share one install folder → merge their product keys.
                    // Prefer showing the plain "AutoCAD 20xx" name when available.
                    var same = result.FirstOrDefault(r => string.Equals(r.CoreConsolePath, exe, StringComparison.OrdinalIgnoreCase));
                    if (same != null)
                    {
                        if (!same.ProductKeys.Contains(productKeyName)) same.ProductKeys.Add(productKeyName);
                        if (productName.StartsWith("AutoCAD 20", StringComparison.OrdinalIgnoreCase)) same.ProductName = productName;
                        continue;
                    }

                    result.Add(new AcadInstallation
                    {
                        Year = year,
                        ProductName = productName,
                        CoreConsolePath = exe,
                        Release = release,
                        ProductKeys = new List<string> { productKeyName }
                    });
                }
            }

            return result.OrderByDescending(r => r.Year).ThenBy(r => r.ProductName).ToList();
        }

        /// <summary>
        /// Starts AutoCAD Core Console (hidden) to eTransmit the whole job. Does not wait – returns the Process.
        /// All console output is written to "&lt;log&gt;.console.txt".
        /// </summary>
        public static Process StartAcadWorker(AcadInstallation acad, EtransmitJob job, string jobFolder)
        {
            string workerDll = FindWorkerDll() ?? throw new FileNotFoundException(
                $"The AutoCAD eTransmit DLL ({WorkerDllName}) was not found in:\n{DescribeWorkerSearchLocations()}\n\nPlease reinstall MscTools.");

            string jobPath = Path.Combine(jobFolder, "job.json");
            File.WriteAllText(jobPath, JsonSerializer.Serialize(job, new JsonSerializerOptions { WriteIndented = true }));

            // Core Console script: each line is one Enter press. Paths are quoted (they may contain spaces).
            // NO extra blank line at the end (a blank line repeats the previous command).
            string scriptPath = Path.Combine(jobFolder, "etransmit.scr");
            File.WriteAllText(scriptPath,
                "NETLOAD\r\n" +
                "\"" + workerDll + "\"\r\n" +
                WorkerCommandName + "\r\n",
                new UTF8Encoding(false));

            // Dedicated AutoCAD profile that trusts the DLL folder (users do not add a Trusted Location themselves).
            // "/p" changes AutoCAD's default profile → it must be restored when AutoCAD exits.
            AcadProfileSession profileSession = AcadProfileService.Prepare(acad, Path.GetDirectoryName(workerDll)!, job.LogPath);

            var psi = new ProcessStartInfo
            {
                FileName = acad.CoreConsolePath,
                Arguments = $"/p {AcadProfileService.ProfileName} /s \"{scriptPath}\"",
                WorkingDirectory = jobFolder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.Environment[JobEnvironmentVariable] = jobPath;

            var consoleLog = new StringBuilder();
            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (s, e) => { if (e.Data != null) lock (consoleLog) consoleLog.AppendLine(e.Data.Replace("\0", string.Empty)); };
            process.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (consoleLog) consoleLog.AppendLine("ERR: " + e.Data.Replace("\0", string.Empty)); };
            process.Exited += (s, e) =>
            {
                try
                {
                    lock (consoleLog) File.WriteAllText(job.LogPath + ".console.txt", consoleLog.ToString());
                }
                catch (Exception ex)
                {
                    AppendLog(job.LogPath, $"Could not write console output:{Environment.NewLine}{ex}");
                }

                try
                {
                    AcadProfileService.Restore(profileSession, job.LogPath);
                }
                catch (Exception ex)
                {
                    // The restore file is still there → the window retries the restore and reports the error to the user
                    AppendLog(job.LogPath, $"ERROR restoring the AutoCAD profile:{Environment.NewLine}{ex}");
                }
            };

            AppendLog(job.LogPath, $"Starting {acad.CoreConsolePath} {psi.Arguments}");
            try
            {
                process.Start();
            }
            catch (Exception ex)
            {
                AppendLog(job.LogPath, $"ERROR starting AutoCAD Core Console:{Environment.NewLine}{ex}");
                AcadProfileService.Restore(profileSession, job.LogPath);
                process.Dispose();
                throw;
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }

        public static EtransmitProgress? TryReadProgress(string progressPath)
        {
            if (!File.Exists(progressPath)) return null;
            try
            {
                return JsonSerializer.Deserialize<EtransmitProgress>(File.ReadAllText(progressPath));
            }
            catch (IOException)
            {
                return null; // AutoCAD is writing – the next read will get it
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static void AppendLog(string logPath, string message)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [Revit] {message}{Environment.NewLine}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[EtransmitExportService] Cannot write log: {ex}");
            }
        }
    }
}
