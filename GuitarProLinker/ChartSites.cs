using System;

namespace GuitarProLinker
{
    /// <summary>
    /// A site with other charts. The Linker only opens these in your web browser: you sign in and download there,
    /// and a downloaded chart is picked up from your Downloads folder (or dropped on the Linker).
    /// </summary>
    public sealed class ChartSite
    {
        public string Name = string.Empty;
        public string Home = string.Empty;
        public Func<string, string> SearchUrl = _ => string.Empty;

        public static readonly ChartSite FeedForge = new()
        {
            Name = "FeedForge",
            Home = "https://feedforge.org/library",
            SearchUrl = q => "https://feedforge.org/library?q=" + Uri.EscapeDataString(q),
        };

        public static readonly ChartSite Ignition = new()
        {
            Name = "Ignition",
            Home = "https://ignition4.customsforge.com/",
            SearchUrl = q => "https://ignition4.customsforge.com/?search=" + Uri.EscapeDataString(q),
        };

        public static readonly ChartSite[] All = { FeedForge, Ignition };
    }
}
