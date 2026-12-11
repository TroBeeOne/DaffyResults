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
        public const long MaxTotalBytes = 512L * 1024 * 1024;

        /// <summary>Approximate memory ceiling for ONE result set. Copying stops there and the tab is marked truncated.</summary>
        public const long MaxBytesPerResultSet = 128L * 1024 * 1024;

        /// <summary>Largest Excel or CSV file the import dialog reads (it is held in memory while the dialog is open). Parquet has no limit: it is read from disk.</summary>
        public const long ExcelImportMaxFileBytes = 200L * 1024 * 1024;

        /// <summary>Parquet export: a row group is written (and its memory freed) at this many rows or about this many bytes.</summary>
        public const int ParquetExportRowsPerGroup = 250_000;
        public const long ParquetExportBytesPerGroup = 64L * 1024 * 1024;

        /// <summary>Parquet export: tables at least this big get a stronger warning before the export.</summary>
        public const long ParquetExportWarnRows = 10_000_000;
        public const long ParquetExportWarnBytes = 5L * 1024 * 1024 * 1024;

        /// <summary>Characters of a value shown in the grid (compact view). The full value is kept and copied.</summary>
        public const int DisplayChars = 250;

        /// <summary>Widest a column starts out (device-independent pixels, about 50 characters). Users can drag it wider.</summary>
        public const double MaxInitialColumnWidth = 300;

        /// <summary>Bytes of a binary value shown in the grid, as hex, before "… (N bytes)".</summary>
        public const int BinaryDisplayBytes = 64;

        /// <summary>Rows included in "Copy as HTML table" (a caption says so when the result has more).</summary>
        public const int HtmlMaxRows = 500;

        /// <summary>Characters per cell in "Copy as HTML table"; longer values end in "…".</summary>
        public const int HtmlMaxCellChars = 1_000;

        /// <summary>Excel's limit on characters in one cell; longer values are cut on export.</summary>
        public const int ExcelMaxCellChars = 32_767;

        /// <summary>SSMS's default "Maximum characters retrieved" for non-XML data; values this long may have been cut by SSMS.</summary>
        public const int SsmsNonXmlCharLimit = 65_535;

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

        /// <summary>Largest execution plan kept with a run (UTF-16 bytes). Bigger plans are skipped with a note; SSMS still shows them.</summary>
        public const long MaxPlanBytes = 64L * 1024 * 1024;

        /// <summary>Approximate bytes of overhead per stored cell (string object header + array slot).</summary>
        public const int PerCellOverheadBytes = 32;
    }
}
