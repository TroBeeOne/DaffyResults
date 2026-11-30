namespace ResultsHistory
{
    /// <summary>All tunable limits in one place.</summary>
    internal static class Limits
    {
        /// <summary>Rows kept per result set. Beyond this the tab is marked "truncated".</summary>
        public const int MaxRowsPerResultSet = 10_000;

        /// <summary>Tabs kept per query window. Oldest dropped first.</summary>
        public const int MaxTabsPerWindow = 50;

        /// <summary>Approximate memory ceiling across all windows (UTF-16 chars * 2 + per-cell overhead). Oldest tabs dropped first.</summary>
        public const long MaxTotalBytes = 256L * 1024 * 1024;

        /// <summary>
        /// Time budget (ms) for copying rows on the UI thread when a query completes. Whatever is left is copied
        /// on a background thread, which is stopped and releases SSMS's temp file before SSMS's next SQL Editor command.
        /// </summary>
        public const int SyncCopyBudgetMs = 100;

        /// <summary>Longest wait (ms) for a background copy to stop when SSMS is about to reuse its result storage.</summary>
        public const int CancelWaitMs = 2_000;

        /// <summary>Consecutive capture failures before the extension disables itself for the session.</summary>
        public const int MaxConsecutiveFailures = 3;

        /// <summary>Characters of query text shown in a tab label.</summary>
        public const int QueryHintChars = 80;

        /// <summary>Approximate bytes of overhead per stored cell (string object header + array slot).</summary>
        public const int PerCellOverheadBytes = 32;
    }
}
