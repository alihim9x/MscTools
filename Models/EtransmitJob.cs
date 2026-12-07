using System.Collections.Generic;

namespace ElementCoordinateExtractor.Models
{
    // =====================================================================
    // Data contract shared by the Revit add-in (MscTool.dll) and the
    // DLL running in AutoCAD Core Console (MscTools.AcadEtransmit.dll).
    // This file is compiled into BOTH projects – no Revit/AutoCAD API references.
    // =====================================================================

    /// <summary>eTransmit work list that Revit hands to AutoCAD.</summary>
    public class EtransmitJob
    {
        /// <summary>Shared log file (AutoCAD appends to it).</summary>
        public string LogPath { get; set; } = string.Empty;

        /// <summary>Progress JSON written by AutoCAD after each sheet, read by Revit for display.</summary>
        public string ProgressPath { get; set; } = string.Empty;

        public List<EtransmitJobItem> Items { get; set; } = new List<EtransmitJobItem>();
    }

    public class EtransmitJobItem
    {
        /// <summary>Sheet identifier (ElementId as string) to match results.</summary>
        public string Key { get; set; } = string.Empty;

        /// <summary>DWG file just exported by Revit (in the temp folder).</summary>
        public string DwgPath { get; set; } = string.Empty;

        /// <summary>Intermediate folder where eTransmit collects files (deleted after zipping).</summary>
        public string PackageFolder { get; set; } = string.Empty;

        /// <summary>Final zip file path.</summary>
        public string ZipPath { get; set; } = string.Empty;
    }

    /// <summary>Progress / results written by AutoCAD.</summary>
    public class EtransmitProgress
    {
        /// <summary>True as soon as the AutoCAD command starts (used to detect that the DLL could not be loaded).</summary>
        public bool Started { get; set; }

        public bool Finished { get; set; }

        public string? FatalError { get; set; }

        public List<EtransmitItemResult> Results { get; set; } = new List<EtransmitItemResult>();
    }

    public class EtransmitItemResult
    {
        public string Key { get; set; } = string.Empty;
        public bool Success { get; set; }
        public string? Error { get; set; }
        public int XrefsBound { get; set; }
        public int FileCount { get; set; }
    }
}
