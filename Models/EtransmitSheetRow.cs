using System.ComponentModel;
using System.Runtime.CompilerServices;
using Autodesk.Revit.DB;

namespace ElementCoordinateExtractor.Models
{
    /// <summary>One sheet row in the Export DWG + eTransmit window.</summary>
    public class EtransmitSheetRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        private string _zipName = string.Empty;
        private string _status = string.Empty;

        public ElementId SheetId { get; }
        public string SheetNumber { get; }
        public string SheetName { get; }
        public string Revision { get; }

        public EtransmitSheetRow(ElementId sheetId, string sheetNumber, string sheetName, string revision)
        {
            SheetId = sheetId;
            SheetNumber = sheetNumber;
            SheetName = sheetName;
            Revision = revision;
        }

        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
        }

        /// <summary>Zip file name (without extension) from the selected naming template.</summary>
        public string ZipName
        {
            get => _zipName;
            set { if (_zipName != value) { _zipName = value; OnPropertyChanged(); } }
        }

        public string Status
        {
            get => _status;
            set { if (_status != value) { _status = value; OnPropertyChanged(); } }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
