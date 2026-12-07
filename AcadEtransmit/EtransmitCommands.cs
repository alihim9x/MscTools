using System;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using AcETransmit;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Runtime;
using ElementCoordinateExtractor.Models;

[assembly: CommandClass(typeof(MscTools.AcadEtransmit.EtransmitCommands))]

namespace MscTools.AcadEtransmit
{
    /// <summary>
    /// Command running in AutoCAD Core Console: reads the work list created by the Revit add-in and,
    /// for each drawing: bind xrefs (if any) → eTransmit (fixed settings) → zip.
    /// </summary>
    public class EtransmitCommands
    {
        /// <summary>Environment variable holding the job JSON path.</summary>
        public const string JobEnvironmentVariable = "MSCTOOLS_ETX_JOB";

        private const string TransmittalProgId = "Transmittal.TransmittalOperation.19";

        private static string _logPath = string.Empty;

        [CommandMethod("MSCTOOLS_ETRANSMIT")]
        public static void RunJob()
        {
            string? jobPath = Environment.GetEnvironmentVariable(JobEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(jobPath) || !File.Exists(jobPath))
            {
                // No job → nowhere to log; print to the console so Revit reads it from stdout.
                Console.WriteLine($"[MscTools] Job file not found: '{jobPath}'");
                return;
            }

            EtransmitJob job;
            try
            {
                job = JsonSerializer.Deserialize<EtransmitJob>(File.ReadAllText(jobPath))
                      ?? throw new InvalidDataException("Job JSON is empty.");
            }
            catch (System.Exception ex)
            {
                Console.WriteLine($"[MscTools] Cannot read job: {ex}");
                return;
            }

            _logPath = job.LogPath;
            var progress = new EtransmitProgress { Started = true };
            WriteProgress(job.ProgressPath, progress);
            Log($"AutoCAD worker started. Drawings: {job.Items.Count}");

            try
            {
                foreach (var item in job.Items)
                {
                    var result = new EtransmitItemResult { Key = item.Key };
                    try
                    {
                        Log($"--- {item.DwgPath}");
                        result.XrefsBound = BindXrefsInPlace(item.DwgPath);
                        result.FileCount = Transmit(item.DwgPath, item.PackageFolder);
                        CreateZip(item.PackageFolder, item.ZipPath);
                        result.Success = true;
                        Log($"OK → {item.ZipPath} ({result.FileCount} files, {result.XrefsBound} xrefs bound)");
                    }
                    catch (System.Exception ex)
                    {
                        result.Success = false;
                        result.Error = ex.Message;
                        Log($"ERROR {item.DwgPath}:{Environment.NewLine}{ex}");
                    }
                    finally
                    {
                        TryDeleteFolder(item.PackageFolder);
                    }

                    progress.Results.Add(result);
                    WriteProgress(job.ProgressPath, progress);
                }
            }
            catch (System.Exception ex)
            {
                progress.FatalError = ex.Message;
                Log($"FATAL ERROR:{Environment.NewLine}{ex}");
            }
            finally
            {
                progress.Finished = true;
                WriteProgress(job.ProgressPath, progress);
                Log("AutoCAD worker finished.");
            }
        }

        /// <summary>
        /// The Transmittal API does NOT bind even with BindType = eBind (verified),
        /// so bind first with Database.BindXrefs. The file is only saved when it actually has xrefs.
        /// </summary>
        private static int BindXrefsInPlace(string dwgPath)
        {
            using var db = new Database(false, true);
            db.ReadDwgFile(dwgPath, FileOpenMode.OpenForReadAndAllShare, true, null);
            db.CloseInput(true);

            var previousDb = HostApplicationServices.WorkingDatabase;
            HostApplicationServices.WorkingDatabase = db;
            try
            {
                db.ResolveXrefs(false, false);
                var xrefIds = new ObjectIdCollection();
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    foreach (ObjectId id in bt)
                    {
                        var btr = (BlockTableRecord)tr.GetObject(id, OpenMode.ForRead);
                        if (btr.IsFromExternalReference && btr.IsResolved)
                        {
                            xrefIds.Add(id);
                        }
                    }
                    tr.Commit();
                }

                if (xrefIds.Count == 0)
                {
                    return 0;
                }

                db.BindXrefs(xrefIds, false); // false = Bind (not Insert)
                db.SaveAs(dwgPath, DwgVersion.Current);
                Log($"Bound {xrefIds.Count} xref(s).");
                return xrefIds.Count;
            }
            finally
            {
                HostApplicationServices.WorkingDatabase = previousDb;
            }
        }

        /// <summary>
        /// eTransmit with fixed settings (as required):
        /// no e-mail, no 'none' plotter, purge, include fonts / textures / data links / photometric webs,
        /// no unloaded references, all files in one folder.
        /// </summary>
        private static int Transmit(string dwgPath, string packageFolder)
        {
            TryDeleteFolder(packageFolder);
            Directory.CreateDirectory(packageFolder);

            var type = Type.GetTypeFromProgID(TransmittalProgId, true)!;
            var op = (TransmittalOperation)Activator.CreateInstance(type)!;

            TransmittalInfo info = op.getTransmittalInfoInterface();
            info.destinationRoot = packageFolder;
            info.preserveSubdirs = 0;
            info.organizedFolder = 0;
            info.depathXrefs = 1;
            info.includeXrefDwg = 1;
            info.includeImageFile = 1;
            info.includeFontFile = 1;
            info.includeMaterialTextureFile = 1;
            info.includeDataLinkFile = 1;
            info.includePhotometricWebFile = 1;
            info.includeUnloadedReferences = 0;
            info.includePlotFile = 0;
            info.resetPlotter = 0;
            info.purgeDatabase = 1;
            info.BindType = BindType.eBind;
            info.saveVersion = SaveDwgFormat.eNoConversion;
            info.defaultOverwriteValue = OverwriteResponseType.eOverwriteYesToAll;

            var addResult = op.addDrawingFile(dwgPath, out TransmittalFile _);
            if (addResult != AddFileReturnVal.eFileAdded)
            {
                throw new InvalidOperationException($"eTransmit could not add the drawing ({addResult}).");
            }

            var graph = op.getTransmittalGraphInterface();
            int fileCount = graph.getNumberOfFiles(0, 0);
            for (int i = 0; i < fileCount; i++)
            {
                var f = graph.getAt(i);
                Log($"   [{f.FileType}] {f.sourcePath}");
            }

            op.createTransmittalPackage();

            string report = op.getTransmittalReport();
            File.WriteAllText(Path.Combine(packageFolder, Path.GetFileNameWithoutExtension(dwgPath) + ".txt"), report);

            return Directory.GetFiles(packageFolder).Length;
        }

        private static void CreateZip(string packageFolder, string zipPath)
        {
            string? dir = Path.GetDirectoryName(zipPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(zipPath)) File.Delete(zipPath);
            ZipFile.CreateFromDirectory(packageFolder, zipPath, CompressionLevel.Optimal, false);
        }

        private static void WriteProgress(string progressPath, EtransmitProgress progress)
        {
            if (string.IsNullOrWhiteSpace(progressPath)) return;
            try
            {
                // Write a temp file, then rename, so Revit never reads a half-written file
                string tmp = progressPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(progress));
                File.Move(tmp, progressPath, true);
            }
            catch (System.Exception ex)
            {
                Log($"Could not write the progress file:{Environment.NewLine}{ex}");
            }
        }

        private static void TryDeleteFolder(string folder)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                {
                    Directory.Delete(folder, true);
                }
            }
            catch (System.Exception ex)
            {
                Log($"Could not delete temp folder '{folder}':{Environment.NewLine}{ex}");
            }
        }

        private static void Log(string message)
        {
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [AutoCAD] {message}";
            Console.WriteLine(line);
            if (string.IsNullOrWhiteSpace(_logPath)) return;
            try
            {
                File.AppendAllText(_logPath, line + Environment.NewLine);
            }
            catch (System.Exception ex)
            {
                Console.WriteLine($"[MscTools] Cannot write log: {ex}");
            }
        }
    }
}
