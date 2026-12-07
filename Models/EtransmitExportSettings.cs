using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ElementCoordinateExtractor.Models
{
    /// <summary>Where the value of a name part comes from.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum EtransmitNamePartSource
    {
        /// <summary>A parameter of the sheet being exported.</summary>
        Sheet,

        /// <summary>A parameter of Project Information.</summary>
        Project,

        /// <summary>Fixed custom text.</summary>
        Text
    }

    /// <summary>
    /// One part of a file name: Prefix + value + Suffix, followed by Separator when another part follows.
    /// When the value is empty, the whole part (prefix, suffix and separator) is skipped.
    /// </summary>
    public class EtransmitNamePart
    {
        public EtransmitNamePartSource Source { get; set; } = EtransmitNamePartSource.Sheet;

        /// <summary>Parameter name (Sheet / Project), or the fixed text (Text).</summary>
        public string Value { get; set; } = string.Empty;

        public string Prefix { get; set; } = string.Empty;
        public string Suffix { get; set; } = string.Empty;
        public string Separator { get; set; } = string.Empty;

        public EtransmitNamePart Clone() => new EtransmitNamePart
        {
            Source = Source,
            Value = Value,
            Prefix = Prefix,
            Suffix = Suffix,
            Separator = Separator
        };

        public static List<EtransmitNamePart> CloneList(IEnumerable<EtransmitNamePart>? parts) =>
            (parts ?? Enumerable.Empty<EtransmitNamePart>()).Select(p => p.Clone()).ToList();

        /// <summary>True when both lists describe the same file name.</summary>
        public static bool SameParts(IReadOnlyList<EtransmitNamePart>? a, IReadOnlyList<EtransmitNamePart>? b)
        {
            a ??= Array.Empty<EtransmitNamePart>();
            b ??= Array.Empty<EtransmitNamePart>();
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].Source != b[i].Source || a[i].Value != b[i].Value || a[i].Prefix != b[i].Prefix
                    || a[i].Suffix != b[i].Suffix || a[i].Separator != b[i].Separator)
                {
                    return false;
                }
            }
            return true;
        }

        private const string LegacyProjectPrefix = "Project:";
        private static readonly Regex LegacyTokenRegex = new Regex(@"\{([^{}]+)\}", RegexOptions.Compiled);

        /// <summary>
        /// Converts the old text pattern ("{Sheet Number}_{Project:Project Number}") into parts:
        /// text before the first token → prefix of the first part; text between tokens → separator of the previous part;
        /// text after the last token → suffix of the last part. A pattern without tokens becomes one Text part.
        /// </summary>
        public static List<EtransmitNamePart> ParseLegacyPattern(string pattern)
        {
            var parts = new List<EtransmitNamePart>();
            var matches = LegacyTokenRegex.Matches(pattern);
            if (matches.Count == 0)
            {
                parts.Add(new EtransmitNamePart { Source = EtransmitNamePartSource.Text, Value = pattern });
                return parts;
            }

            int position = 0;
            string leading = string.Empty;
            foreach (Match m in matches)
            {
                string literal = pattern.Substring(position, m.Index - position);
                if (parts.Count == 0) leading = literal;
                else parts[parts.Count - 1].Separator = literal;

                string token = m.Groups[1].Value.Trim();
                var part = token.StartsWith(LegacyProjectPrefix, StringComparison.OrdinalIgnoreCase)
                    ? new EtransmitNamePart { Source = EtransmitNamePartSource.Project, Value = token.Substring(LegacyProjectPrefix.Length).Trim() }
                    : new EtransmitNamePart { Source = EtransmitNamePartSource.Sheet, Value = token };
                parts.Add(part);
                position = m.Index + m.Length;
            }

            parts[0].Prefix = leading;
            parts[parts.Count - 1].Suffix = pattern.Substring(position);
            return parts;
        }
    }

    /// <summary>An export profile: custom file name + output folder.</summary>
    public class EtransmitProfile
    {
        public string Name { get; set; } = string.Empty;
        public List<EtransmitNamePart> Parts { get; set; } = new List<EtransmitNamePart>();
        public string? OutputFolder { get; set; }

        public EtransmitProfile Clone() => new EtransmitProfile
        {
            Name = Name,
            Parts = EtransmitNamePart.CloneList(Parts),
            OutputFolder = OutputFolder
        };

        public override string ToString() => Name;
    }

    /// <summary>
    /// Old naming template (before profiles). Only read to migrate old settings / exchange files.
    /// </summary>
    public class EtransmitLegacyNamingTemplate
    {
        public string Name { get; set; } = string.Empty;
        public List<EtransmitNamePart>? Parts { get; set; }
        public string? Pattern { get; set; }

        public List<EtransmitNamePart> GetParts()
        {
            if (Parts != null && Parts.Count > 0) return EtransmitNamePart.CloneList(Parts);
            if (!string.IsNullOrWhiteSpace(Pattern)) return EtransmitNamePart.ParseLegacyPattern(Pattern);
            return new List<EtransmitNamePart>();
        }
    }

    /// <summary>
    /// Export DWG + eTransmit settings, saved PER PROJECT:
    /// %APPDATA%\MscTools\EtransmitExport\Projects\&lt;project key hash&gt;.json
    /// Reopening the project reloads its profiles, the last profile used, export setup and AutoCAD choice.
    /// </summary>
    public class EtransmitProjectSettings
    {
        public const string DefaultProfileName = "Default";

        public string ProjectKey { get; set; } = string.Empty;
        public List<EtransmitProfile> Profiles { get; set; } = new List<EtransmitProfile>();
        public string? ActiveProfileName { get; set; }

        // Not part of a profile – remembered per project
        public string? ExportSetupName { get; set; }
        public string? AcadCoreConsolePath { get; set; }
        public string? LastSheetSetName { get; set; }

        // ---- Legacy fields (before profiles): read once to migrate, never written ----
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<EtransmitLegacyNamingTemplate>? Templates { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ActiveTemplateName { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? OutputFolder { get; set; }

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

        public static string SettingsFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MscTools", "EtransmitExport", "Projects");

        private static string GetFilePath(string projectKey)
        {
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(projectKey.ToLowerInvariant()));
            string id = Convert.ToHexString(hash).Substring(0, 16);
            return Path.Combine(SettingsFolder, id + ".json");
        }

        /// <summary>Loads the project's settings, or creates new ones with a default profile. Read errors are thrown for the UI to show.</summary>
        public static EtransmitProjectSettings Load(string projectKey)
        {
            string path = GetFilePath(projectKey);
            EtransmitProjectSettings? settings = null;
            if (File.Exists(path))
            {
                settings = JsonSerializer.Deserialize<EtransmitProjectSettings>(File.ReadAllText(path), JsonOptions);
            }

            settings ??= new EtransmitProjectSettings();
            settings.ProjectKey = projectKey;
            settings.Profiles ??= new List<EtransmitProfile>();
            settings.MigrateLegacyTemplates();
            settings.EnsureDefaultProfile();
            return settings;
        }

        /// <summary>Old naming templates become profiles that use the project's old output folder.</summary>
        private void MigrateLegacyTemplates()
        {
            if (Profiles.Count == 0 && Templates != null)
            {
                foreach (var t in Templates.Where(t => !string.IsNullOrWhiteSpace(t.Name)))
                {
                    if (FindProfile(t.Name) != null) continue;
                    Profiles.Add(new EtransmitProfile { Name = t.Name.Trim(), Parts = t.GetParts(), OutputFolder = OutputFolder });
                }
                ActiveProfileName ??= ActiveTemplateName;
            }

            if (Profiles.Count == 0 && !string.IsNullOrWhiteSpace(OutputFolder))
            {
                var profile = CreateDefaultProfile();
                profile.OutputFolder = OutputFolder;
                Profiles.Add(profile);
            }

            Templates = null;
            ActiveTemplateName = null;
            OutputFolder = null;
        }

        public void Save()
        {
            Directory.CreateDirectory(SettingsFolder);
            File.WriteAllText(GetFilePath(ProjectKey), JsonSerializer.Serialize(this, JsonOptions));
        }

        public static EtransmitProfile CreateDefaultProfile() => new EtransmitProfile
        {
            Name = DefaultProfileName,
            Parts = { new EtransmitNamePart { Source = EtransmitNamePartSource.Sheet, Value = "Sheet Number" } }
        };

        public void EnsureDefaultProfile()
        {
            Profiles.RemoveAll(p => p == null || string.IsNullOrWhiteSpace(p.Name));
            foreach (var p in Profiles) p.Parts ??= new List<EtransmitNamePart>();
            if (Profiles.Count == 0)
            {
                Profiles.Add(CreateDefaultProfile());
            }
            if (ActiveProfileName == null || FindProfile(ActiveProfileName) == null)
            {
                ActiveProfileName = Profiles[0].Name;
            }
        }

        public EtransmitProfile? FindProfile(string? name) =>
            name == null ? null : Profiles.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.CurrentCultureIgnoreCase));

        /// <summary>Adds the profile, or overwrites the one with the same name. Returns the stored profile.</summary>
        public EtransmitProfile UpsertProfile(EtransmitProfile profile)
        {
            var copy = profile.Clone();
            var existing = FindProfile(copy.Name);
            if (existing != null)
            {
                existing.Parts = copy.Parts;
                existing.OutputFolder = copy.OutputFolder;
                return existing;
            }
            Profiles.Add(copy);
            return copy;
        }

        // ------------------------------------------------------------------
        // Export / import profiles to a file to share with colleagues
        // ------------------------------------------------------------------

        private class ProfileExchangeFile
        {
            public string Format { get; set; } = ExchangeFormat;
            public int Version { get; set; } = 1;
            public List<EtransmitProfile>? Profiles { get; set; }

            // Old naming template files ("MscTools.EtransmitNamingTemplates")
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public List<EtransmitLegacyNamingTemplate>? Templates { get; set; }
        }

        private const string ExchangeFormat = "MscTools.EtransmitProfiles";
        private const string LegacyExchangeFormat = "MscTools.EtransmitNamingTemplates";

        public void ExportProfiles(string filePath)
        {
            var data = new ProfileExchangeFile { Profiles = Profiles.Select(p => p.Clone()).ToList() };
            File.WriteAllText(filePath, JsonSerializer.Serialize(data, JsonOptions));
        }

        /// <summary>
        /// Imports profiles from a file; profiles with the same name are overwritten. Returns the number imported.
        /// Old naming template files are accepted too (an existing profile keeps its output folder).
        /// </summary>
        public int ImportProfiles(string filePath)
        {
            var data = JsonSerializer.Deserialize<ProfileExchangeFile>(File.ReadAllText(filePath), JsonOptions);
            if (data == null || (data.Format != ExchangeFormat && data.Format != LegacyExchangeFormat))
            {
                throw new InvalidDataException("This file is not an MscTools eTransmit profile file.");
            }

            int count = 0;
            foreach (var p in (data.Profiles ?? new List<EtransmitProfile>()).Where(p => p != null && !string.IsNullOrWhiteSpace(p.Name)))
            {
                p.Name = p.Name.Trim();
                p.Parts ??= new List<EtransmitNamePart>();
                UpsertProfile(p);
                count++;
            }

            foreach (var t in (data.Templates ?? new List<EtransmitLegacyNamingTemplate>()).Where(t => !string.IsNullOrWhiteSpace(t.Name)))
            {
                string name = t.Name.Trim();
                UpsertProfile(new EtransmitProfile { Name = name, Parts = t.GetParts(), OutputFolder = FindProfile(name)?.OutputFolder });
                count++;
            }
            return count;
        }
    }
}
