using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace ResultsHistory
{
    /// <summary>Excel or CSV, chosen by file extension.</summary>
    internal static class ImportFile
    {
        public const string DialogFilter = "Excel or CSV files (*.xlsx;*.xlsm;*.xlsb;*.xls;*.csv;*.tsv;*.txt)|*.xlsx;*.xlsm;*.xlsb;*.xls;*.csv;*.tsv;*.txt" +
                                           "|Excel workbooks (*.xlsx;*.xlsm;*.xlsb;*.xls)|*.xlsx;*.xlsm;*.xlsb;*.xls|CSV / text files (*.csv;*.tsv;*.txt)|*.csv;*.tsv;*.txt";

        public static bool Supported(string path) =>
            CsvImport.IsCsv(path) || ExcelImport.WorkbookType(path) != Sylvan.Data.Excel.ExcelWorkbookType.Unknown;

        /// <summary>First pass: one entry per sheet (Excel) or one for the file (CSV).</summary>
        public static List<ExcelImport.SheetInfo> Survey(byte[] file, string path, CancellationToken ct) =>
            CsvImport.IsCsv(path)
                ? new List<ExcelImport.SheetInfo> { CsvImport.Survey(file, path, ct) }
                : ExcelImport.Survey(file, ExcelImport.WorkbookType(path), ct);

        /// <summary>Second pass for the loader.</summary>
        public static Func<ExcelImport.SheetInfo, CancellationToken, ImportRows> Opener(byte[] file, string path)
        {
            if (CsvImport.IsCsv(path)) return (info, ct) => CsvImport.OpenRows(file, path, info, ct);
            var type = ExcelImport.WorkbookType(path);
            return (info, ct) =>
            {
                var excel = ExcelImport.Open(file, type);
                try { return new ExcelImport.SheetReader(excel, info, ct); }
                catch { excel.Dispose(); throw; }
            };
        }

        public static string DefaultTempName(ExcelImport.SheetInfo info) => ExcelImport.DefaultTempName(info.NameHint ?? info.Sheet);
    }

    /// <summary>
    /// Creates LOCAL temp tables (#name only) on the query window's own connection and bulk-loads sheets into them.
    /// Runs on a background thread while the modal import dialog keeps the user from starting a query in SSMS,
    /// so nothing else uses the connection meanwhile. Commands are plain text without parameters: SqlClient then
    /// sends them as ordinary batches, so the temp tables belong to the session (sp_executesql would drop them).
    /// </summary>
    internal static class TempTableLoader
    {
        public sealed class Job
        {
            public ExcelImport.SheetInfo Info;
            public string TempName;
            public volatile ImportRows Current;   // for progress
            public bool Done, Ok;
            public long Rows;
            public string Result;
        }

        /// <summary>Checks that must pass before anything is created. Returns null when OK, or the reason.</summary>
        public static string Preflight(IDbConnection conn, IList<Job> jobs, bool replace)
        {
            // Only local #temp tables, whatever the caller passes: never a real table or a ##global temp table.
            foreach (var j in jobs)
                if (ExcelImport.ValidateTempName(j.TempName) is string bad) return $"\"{j.TempName}\": {bad}";
            int tran = Convert.ToInt32(Scalar(conn, "SELECT @@TRANCOUNT;"));
            if (tran > 0)
                return $"This query window has an open transaction (@@TRANCOUNT = {tran}). Commit or roll it back first: bulk loading can't run inside it.";
            if (!replace)
            {
                var existing = jobs.Where(j => Scalar(conn, "SELECT OBJECT_ID(" + ExcelImport.Literal("tempdb.." + ExcelImport.Quote(j.TempName)) + ");") is int)
                                   .Select(j => j.TempName).ToList();
                if (existing.Count > 0)
                    return "These temp tables already exist in this session: " + string.Join(", ", existing) +
                           ". Rename them, or tick \"Replace temp tables that already exist\".";
            }
            return null;
        }

        /// <param name="openRows">Opens the second pass over one sheet/file (Excel or CSV).</param>
        public static void Run(IDbConnection conn, Func<ExcelImport.SheetInfo, CancellationToken, ImportRows> openRows, IList<Job> jobs, bool replace, CancellationToken ct)
        {
            foreach (var j in jobs)
                if (ExcelImport.ValidateTempName(j.TempName) != null) throw new ArgumentException("Only local #temp tables can be created: " + j.TempName);
            // SET IMPLICIT_TRANSACTIONS ON (an SSMS option) would open a transaction at CREATE TABLE, and SqlBulkCopy
            // refuses to run inside one: switch it off for the load and put it back afterwards.
            bool implicitTran = (Convert.ToInt32(Scalar(conn, "SELECT @@OPTIONS;")) & 2) != 0;
            if (implicitTran) Exec(conn, "SET IMPLICIT_TRANSACTIONS OFF;");
            try
            {
                foreach (var job in jobs)
                {
                    if (ct.IsCancellationRequested) { job.Result = "Not loaded (cancelled)"; job.Done = true; continue; }
                    string table = ExcelImport.Quote(job.TempName);
                    bool created = false;
                    try
                    {
                        if (replace) Exec(conn, "IF OBJECT_ID(" + ExcelImport.Literal("tempdb.." + table) + ") IS NOT NULL DROP TABLE " + table + ";");
                        Exec(conn, ExcelImport.CreateTableSql(job.TempName, job.Info.Columns));
                        created = true;
                        using (var rows = openRows(job.Info, ct))
                        {
                            job.Current = rows;
                            BulkCopy(conn, table, rows);
                        }
                        job.Rows = Convert.ToInt64(Scalar(conn, "SELECT COUNT_BIG(*) FROM " + table + ";"));
                        job.Ok = true;
                        job.Result = $"Created, {job.Rows:N0} rows";
                    }
                    catch (Exception ex)
                    {
                        // Never half a table: drop whatever was created.
                        if (created) { try { Exec(conn, "IF OBJECT_ID(" + ExcelImport.Literal("tempdb.." + table) + ") IS NOT NULL DROP TABLE " + table + ";"); } catch { } }
                        job.Result = ct.IsCancellationRequested || ex is OperationCanceledException || ex.InnerException is OperationCanceledException
                            ? "Cancelled, not created"
                            : "Failed: " + ExcelImport.FirstLine((ex.InnerException ?? ex).Message);
                    }
                    finally { job.Current = null; job.Done = true; }
                }
            }
            finally
            {
                if (implicitTran) { try { Exec(conn, "SET IMPLICIT_TRANSACTIONS ON;"); } catch (Exception ex) { Log.Error("restore IMPLICIT_TRANSACTIONS", ex); } }
            }
        }

        /// <summary>SqlBulkCopy from the SqlClient assembly SSMS itself uses (found at runtime, no compile-time reference).</summary>
        private static void BulkCopy(IDbConnection conn, string table, IDataReader rows)
        {
            var ct = conn.GetType();
            var bcType = ct.Assembly.GetType(ct.Namespace + ".SqlBulkCopy", throwOnError: false)
                         ?? throw new NotSupportedException("SqlBulkCopy was not found next to " + ct.FullName + ".");
            var bc = Activator.CreateInstance(bcType, conn);
            try
            {
                bcType.GetProperty("DestinationTableName").SetValue(bc, table, null);
                bcType.GetProperty("BulkCopyTimeout").SetValue(bc, 0, null);           // no timeout; Cancel stops it
                bcType.GetProperty("EnableStreaming")?.SetValue(bc, true, null);
                var write = bcType.GetMethod("WriteToServer", new[] { typeof(IDataReader) })
                            ?? throw new NotSupportedException("SqlBulkCopy.WriteToServer(IDataReader) was not found.");
                try { write.Invoke(bc, new object[] { rows }); }
                catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
            }
            finally { (bc as IDisposable)?.Dispose(); }
        }

        private static object Scalar(IDbConnection conn, string sql)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = sql; cmd.CommandType = CommandType.Text; cmd.CommandTimeout = 60;
                return cmd.ExecuteScalar();
            }
        }

        private static void Exec(IDbConnection conn, string sql)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = sql; cmd.CommandType = CommandType.Text; cmd.CommandTimeout = 60;
                cmd.ExecuteNonQuery();
            }
        }
    }
}
