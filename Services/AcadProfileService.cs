using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Win32;

namespace ElementCoordinateExtractor.Services
{
    /// <summary>Information needed to restore AutoCAD's default profile after a run.</summary>
    public class AcadProfileSession
    {
        /// <summary>Profiles key path in HKCU, e.g. Software\Autodesk\AutoCAD\R26.0\ACAD-A101:409\Profiles</summary>
        public string ProfilesKeyPath { get; set; } = string.Empty;

        /// <summary>The user's default profile before MscTools ran.</summary>
        public string PreviousDefaultProfile { get; set; } = string.Empty;
    }

    /// <summary>
    /// Manages the dedicated AutoCAD profile "MscTools_Etransmit" used by AutoCAD Core Console:
    ///  - copied from the user's current profile (keeps font / support paths),
    ///  - only this dedicated profile gets the MscTools DLL folder added to TRUSTEDPATHS,
    ///  - accoreconsole runs with /p; afterwards the default profile is RESTORED and the dedicated profile deleted.
    /// Reason: "accoreconsole /p" also changes AutoCAD's default profile (verified 2026-12-05).
    /// The profile the user works with is NOT modified.
    /// </summary>
    public static class AcadProfileService
    {
        public const string ProfileName = "MscTools_Etransmit";

        // Restore may be called at the same time from Process.Exited (background thread) and from the window
        private static readonly object SyncRoot = new object();

        /// <summary>File remembering the previous profile – used to recover if the previous run was interrupted (Revit crashed...).</summary>
        private static string RestoreFilePath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "MscTools", "EtransmitExport", "acad_profile_restore.json");

        /// <summary>
        /// Picks the product accoreconsole will use: HKCU\Software\Autodesk\AutoCAD\&lt;release&gt;\CurVer
        /// (if it belongs to the selected AutoCAD), otherwise the first product that already has Profiles in HKCU.
        /// </summary>
        public static string GetProfilesKeyPath(AcadInstallation acad)
        {
            string releasePath = $@"Software\Autodesk\AutoCAD\{acad.Release}";
            using RegistryKey? releaseKey = Registry.CurrentUser.OpenSubKey(releasePath);
            if (releaseKey == null)
            {
                throw new InvalidOperationException(
                    $"No user settings found for {acad.ProductName}. Open {acad.ProductName} once, close it, then run again.");
            }

            var candidates = acad.ProductKeys.ToList();
            if (releaseKey.GetValue("CurVer") is string curVer && candidates.Contains(curVer, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Remove(curVer);
                candidates.Insert(0, curVer);
            }

            foreach (string productKey in candidates)
            {
                string profilesPath = $@"{releasePath}\{productKey}\Profiles";
                using RegistryKey? profiles = Registry.CurrentUser.OpenSubKey(profilesPath);
                if (profiles != null && profiles.GetSubKeyNames().Length > 0) return profilesPath;
            }

            throw new InvalidOperationException(
                $"No user profile found for {acad.ProductName}. Open {acad.ProductName} once, close it, then run again.");
        }

        /// <summary>(Re)creates the dedicated profile trusting <paramref name="trustedFolder"/>. Returns the restore information.</summary>
        public static AcadProfileSession Prepare(AcadInstallation acad, string trustedFolder, string logPath)
        {
            RecoverIfNeeded(logPath);

            lock (SyncRoot)
            {
                return PrepareCore(acad, trustedFolder, logPath);
            }
        }

        private static AcadProfileSession PrepareCore(AcadInstallation acad, string trustedFolder, string logPath)
        {
            string profilesPath = GetProfilesKeyPath(acad);
            using RegistryKey profiles = Registry.CurrentUser.OpenSubKey(profilesPath, true)
                ?? throw new InvalidOperationException($"Could not open HKCU\\{profilesPath}");

            string previous = profiles.GetValue(string.Empty) as string ?? string.Empty;
            var subKeys = profiles.GetSubKeyNames();

            // Source profile: the current default profile, otherwise the first one (not the MscTools one)
            string source = subKeys.Contains(previous) && previous != ProfileName
                ? previous
                : subKeys.FirstOrDefault(n => n != ProfileName)
                  ?? throw new InvalidOperationException("There is no AutoCAD profile to copy.");

            // In case the default profile is stuck on the MscTools profile
            if (previous == ProfileName || string.IsNullOrEmpty(previous)) previous = source;

            var session = new AcadProfileSession { ProfilesKeyPath = profilesPath, PreviousDefaultProfile = previous };
            SaveRestoreFile(session);

            if (subKeys.Contains(ProfileName)) profiles.DeleteSubKeyTree(ProfileName);
            using (RegistryKey src = profiles.OpenSubKey(source)!)
            using (RegistryKey dst = profiles.CreateSubKey(ProfileName))
            {
                CopyKey(src, dst);
            }

            using (RegistryKey variables = profiles.CreateSubKey($@"{ProfileName}\Variables"))
            {
                string existing = variables.GetValue("TRUSTEDPATHS") as string ?? string.Empty;
                string folder = trustedFolder.TrimEnd('\\');
                bool already = existing.Split(';').Any(p => string.Equals(p.Trim().TrimEnd('\\'), folder, StringComparison.OrdinalIgnoreCase));
                if (!already)
                {
                    variables.SetValue("TRUSTEDPATHS", string.IsNullOrEmpty(existing) ? folder : folder + ";" + existing, RegistryValueKind.String);
                }
            }

            EtransmitExportService.AppendLog(logPath,
                $"Created dedicated AutoCAD profile '{ProfileName}' from '{source}' (HKCU\\{profilesPath}), trusting folder: {trustedFolder}. Previous default profile: '{previous}'.");
            return session;
        }

        /// <summary>Restores the previous default profile and deletes the dedicated profile. Errors are logged, then thrown for the caller to show.</summary>
        public static void Restore(AcadProfileSession session, string logPath)
        {
            lock (SyncRoot)
            {
                RestoreCore(session, logPath);
            }
        }

        private static void RestoreCore(AcadProfileSession session, string logPath)
        {
            using (RegistryKey? profiles = Registry.CurrentUser.OpenSubKey(session.ProfilesKeyPath, true))
            {
                if (profiles != null)
                {
                    string current = profiles.GetValue(string.Empty) as string ?? string.Empty;
                    if (current == ProfileName || string.IsNullOrEmpty(current))
                    {
                        profiles.SetValue(string.Empty, session.PreviousDefaultProfile, RegistryValueKind.String);
                    }
                    if (profiles.GetSubKeyNames().Contains(ProfileName))
                    {
                        profiles.DeleteSubKeyTree(ProfileName);
                    }
                }
            }

            if (File.Exists(RestoreFilePath)) File.Delete(RestoreFilePath);
            EtransmitExportService.AppendLog(logPath, $"Restored AutoCAD default profile to '{session.PreviousDefaultProfile}' and deleted profile '{ProfileName}'.");
        }

        /// <summary>If the previous run did not restore the profile (Revit crashed...), restore it now.</summary>
        public static void RecoverIfNeeded(string logPath)
        {
            lock (SyncRoot)
            {
                if (!File.Exists(RestoreFilePath)) return;

                var session = JsonSerializer.Deserialize<AcadProfileSession>(File.ReadAllText(RestoreFilePath));
                if (session == null || string.IsNullOrWhiteSpace(session.ProfilesKeyPath))
                {
                    File.Delete(RestoreFilePath);
                    return;
                }

                EtransmitExportService.AppendLog(logPath, "The previous run did not restore the AutoCAD profile – restoring now.");
                RestoreCore(session, logPath);
            }
        }

        private static void SaveRestoreFile(AcadProfileSession session)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RestoreFilePath)!);
            File.WriteAllText(RestoreFilePath, JsonSerializer.Serialize(session));
        }

        private static void CopyKey(RegistryKey source, RegistryKey destination)
        {
            foreach (string valueName in source.GetValueNames())
            {
                object? value = source.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (value == null) continue;
                destination.SetValue(valueName, value, source.GetValueKind(valueName));
            }

            foreach (string subName in source.GetSubKeyNames())
            {
                using RegistryKey? sub = source.OpenSubKey(subName);
                if (sub == null) continue;
                using RegistryKey destSub = destination.CreateSubKey(subName);
                CopyKey(sub, destSub);
            }
        }
    }
}
