using System;
using System.ComponentModel;
using Microsoft.VisualStudio.Shell;

namespace ResultsHistory
{
    /// <summary>Tools > Options > Results History > General. "Enabled" is the global kill switch.</summary>
    public sealed class OptionsPage : DialogPage
    {
        [Category("General")]
        [DisplayName("Enabled")]
        [Description("Master switch. When off, Results History registers no hooks on SSMS, captures nothing, and its window is empty. Takes effect immediately.")]
        public bool Enabled { get; set; } = true;

        [Category("Limits (fixed in this version)")]
        [DisplayName("Max rows per result set")]
        public int MaxRows => Limits.MaxRowsPerResultSet;

        [Category("Limits (fixed in this version)")]
        [DisplayName("Max tabs per query window")]
        public int MaxTabs => Limits.MaxTabsPerWindow;

        [Category("Limits (fixed in this version)")]
        [DisplayName("Memory ceiling (MB)")]
        public long MaxMegabytes => Limits.MaxTotalBytes / (1024 * 1024);

        public event EventHandler Applied;

        protected override void OnApply(PageApplyEventArgs e)
        {
            base.OnApply(e);
            if (e.ApplyBehavior == ApplyKind.Apply)
            {
                try { Applied?.Invoke(this, EventArgs.Empty); } catch (Exception ex) { Log.Error("OptionsPage.Applied", ex); }
            }
        }
    }
}
