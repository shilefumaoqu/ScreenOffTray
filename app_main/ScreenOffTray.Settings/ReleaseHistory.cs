using System.IO;
using System.Web.Script.Serialization;

namespace ScreenOffTray.SettingsUi
{
    internal sealed class ReleaseHistoryEntry
    {
        public string Version { get; set; }
        public string Date { get; set; }
        public bool Candidate { get; set; }
        public ReleaseHistorySection[] Sections { get; set; }
    }

    internal sealed class ReleaseHistorySection
    {
        public string Kind { get; set; }
        public string[] Zh { get; set; }
        public string[] En { get; set; }
    }

    internal static class ReleaseHistory
    {
        internal static ReleaseHistoryEntry[] Read()
        {
            using (var stream = typeof(ReleaseHistory).Assembly.GetManifestResourceStream("ScreenOffTray.ReleaseHistory.json"))
            using (var reader = new StreamReader(stream))
                return new JavaScriptSerializer().Deserialize<ReleaseHistoryEntry[]>(reader.ReadToEnd());
        }
    }
}
