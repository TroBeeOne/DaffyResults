using System;
using System.Collections;
using System.Collections.Specialized;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

namespace ResultsHistory
{
    /// <summary>
    /// The ONLY place that knows SSMS 22 internal type and member names (verified in Phase 0, see FINDINGS.md).
    /// Everything is resolved once; if anything is missing the extension goes inert with one notice.
    /// </summary>
    internal sealed class SsmsInternals
    {
        public const string EditorTypeName = "Microsoft.SqlServer.Management.UI.VSIntegration.Editors.SqlScriptEditorControl";
        private const string ResultsControlTypeName = "Microsoft.SqlServer.Management.UI.VSIntegration.Editors.DisplaySQLResultsControl";
        private const string GridPageTypeName = "Microsoft.SqlServer.Management.UI.VSIntegration.Editors.GridResultsTabPage";
        private const string ContainerTypeName = "Microsoft.SqlServer.Management.QueryExecution.ResultSetAndGridContainer";
        private const string ResultSetTypeName = "Microsoft.SqlServer.Management.QueryExecution.QEResultSet";
        private const string SqlExecTypeName = "Microsoft.SqlServer.Management.QueryExecution.QESQLExec";
        private const string CompletedArgsTypeName = "Microsoft.SqlServer.Management.QueryExecution.ScriptExecutionCompletedEventArgs";
        private const string StorageViewIfaceName = "Microsoft.SqlServer.Management.UI.Grid.IStorageView";
        private const string DataStorageIfaceName = "Microsoft.SqlServer.Management.UI.Grid.IDataStorage";

        private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private FieldInfo _editorResultsControl;      // SqlScriptEditorControl.m_sqlResultsControl
        private EventInfo _completedEvent;            // DisplaySQLResultsControl.ScriptExecutionCompleted
        private PropertyInfo _execMode;               // DisplaySQLResultsControl.SqlExecutionMode
        private FieldInfo _gridPage;                  // DisplaySQLResultsControl.m_gridResultsPage
        private FieldInfo _containers;                // GridResultsTabPage.m_gridContainers
        private PropertyInfo _containerResultSet;     // ResultSetAndGridContainer.QEResultSet
        private PropertyInfo _rsColumnNames, _rsTotalRows, _rsDataCols, _rsTotalCols;
        private FieldInfo _rsStorage;                 // QEResultSet.m_storage
        private FieldInfo _execTextSpan;              // QESQLExec.textSpan
        private PropertyInfo _completedResult;        // ScriptExecutionCompletedEventArgs.ExecutionResult
        private MethodInfo _rsServerTypeName;         // QEResultSet.GetServerDataTypeName(int) - OPTIONAL (display only)

        // Resolved lazily from the first real storage object (assembly loads late).
        private Func<object, object> _getStorageView;
        private Func<object, long, int, string> _getCellString;

        public Type CompletedHandlerType => _completedEvent.EventHandlerType;

        public static SsmsInternals TryCreate(Type editorType, out string error)
        {
            try
            {
                var asm = editorType.Assembly;
                Type T(string n) => asm.GetType(n, throwOnError: false) ?? throw new MissingMemberException("type " + n);
                FieldInfo F(Type t, string n) => FindField(t, n) ?? throw new MissingMemberException(t.Name + "." + n);
                PropertyInfo P(Type t, string n) => FindProp(t, n) ?? throw new MissingMemberException(t.Name + "." + n);

                var rcType = T(ResultsControlTypeName);
                var rsType = T(ResultSetTypeName);
                var x = new SsmsInternals
                {
                    _editorResultsControl = F(editorType, "m_sqlResultsControl"),
                    _completedEvent = FindEvent(rcType, "ScriptExecutionCompleted") ?? throw new MissingMemberException(rcType.Name + ".ScriptExecutionCompleted"),
                    _execMode = P(rcType, "SqlExecutionMode"),
                    _gridPage = F(rcType, "m_gridResultsPage"),
                    _containers = F(T(GridPageTypeName), "m_gridContainers"),
                    _containerResultSet = P(T(ContainerTypeName), "QEResultSet"),
                    _rsColumnNames = P(rsType, "ColumnNames"),
                    _rsTotalRows = P(rsType, "TotalNumberOfRows"),
                    _rsDataCols = P(rsType, "NumberOfDataColumns"),
                    _rsTotalCols = P(rsType, "TotalNumberOfColumns"),
                    _rsStorage = F(rsType, "m_storage"),
                    _execTextSpan = F(T(SqlExecTypeName), "textSpan"),
                    _completedResult = P(T(CompletedArgsTypeName), "ExecutionResult"),
                    _rsServerTypeName = rsType.GetMethod("GetServerDataTypeName", Inst, null, new[] { typeof(int) }, null),
                };
                if (x._rsServerTypeName == null) Log.Info("QEResultSet.GetServerDataTypeName not found; all columns are shown as text.");
                if (x._completedEvent.GetAddMethod(true) == null || x._completedEvent.GetRemoveMethod(true) == null)
                    throw new MissingMemberException("ScriptExecutionCompleted add/remove");
                error = null;
                return x;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        public object GetResultsControl(object editor) => _editorResultsControl.GetValue(editor);

        public void AddCompleted(object resultsControl, Delegate handler) => _completedEvent.GetAddMethod(true).Invoke(resultsControl, new object[] { handler });
        public void RemoveCompleted(object resultsControl, Delegate handler) => _completedEvent.GetRemoveMethod(true).Invoke(resultsControl, new object[] { handler });

        public string GetExecutionMode(object resultsControl) => _execMode.GetValue(resultsControl, null)?.ToString();

        public string GetExecutionResult(EventArgs e) => _completedResult.GetValue(e, null)?.ToString();

        /// <summary>The exact text SSMS executed (selection or whole script), from the QESQLExec sender.</summary>
        public string GetExecutedText(object sqlExec)
        {
            if (sqlExec == null) return null;
            var f = FindField(sqlExec.GetType(), "textSpan");
            var span = (f ?? _execTextSpan).GetValue(sqlExec);
            return span == null ? null : FindProp(span.GetType(), "Text")?.GetValue(span, null) as string;
        }

        /// <summary>One entry per result set of the last execution, in SSMS's order.</summary>
        public IList GetContainers(object resultsControl)
        {
            var page = _gridPage.GetValue(resultsControl);
            return page == null ? null : (IList)_containers.GetValue(page);
        }

        public object GetResultSet(object container) => _containerResultSet.GetValue(container, null);
        public string[] GetColumnNames(object rs) => ((StringCollection)_rsColumnNames.GetValue(rs, null)).Cast<string>().ToArray();
        public long GetTotalRows(object rs) => (long)_rsTotalRows.GetValue(rs, null);
        public int GetDataColumnCount(object rs) => (int)_rsDataCols.GetValue(rs, null);

        /// <summary>SQL Server type name of each data column ("" where unknown). Never throws.</summary>
        public string[] GetColumnTypes(object rs, int count)
        {
            var a = new string[count];
            for (int c = 0; c < count; c++)
            {
                try { a[c] = _rsServerTypeName?.Invoke(rs, new object[] { c }) as string ?? ""; }
                catch { a[c] = ""; }
            }
            return a;
        }

        /// <summary>
        /// A NEW storage view with its own file reader and cursor, so reading never disturbs the grid.
        /// The caller must Dispose it, and must not hold it once SSMS starts its next execution.
        /// </summary>
        public object OpenOwnView(object rs)
        {
            var storage = _rsStorage.GetValue(rs);
            if (storage == null) return null;
            if (_getStorageView == null)
            {
                var iface = storage.GetType().GetInterface(DataStorageIfaceName) ?? throw new MissingMemberException(DataStorageIfaceName);
                var m = iface.GetMethod("GetStorageView") ?? throw new MissingMemberException(DataStorageIfaceName + ".GetStorageView");
                var p = Expression.Parameter(typeof(object));
                _getStorageView = Expression.Lambda<Func<object, object>>(
                    Expression.Convert(Expression.Call(Expression.Convert(p, iface), m), typeof(object)), p).Compile();
            }
            var view = _getStorageView(storage);
            if (view != null && _getCellString == null)
            {
                var iface = view.GetType().GetInterface(StorageViewIfaceName) ?? throw new MissingMemberException(StorageViewIfaceName);
                var m = iface.GetMethod("GetCellDataAsString", new[] { typeof(long), typeof(int) }) ?? throw new MissingMemberException(StorageViewIfaceName + ".GetCellDataAsString");
                var pv = Expression.Parameter(typeof(object)); var pr = Expression.Parameter(typeof(long)); var pc = Expression.Parameter(typeof(int));
                _getCellString = Expression.Lambda<Func<object, long, int, string>>(
                    Expression.Call(Expression.Convert(pv, iface), m, pr, pc), pv, pr, pc).Compile();
            }
            return view;
        }

        /// <summary>Read one cell (storage column index, i.e. 0 = first data column) as SSMS's display string.</summary>
        public string ReadCell(object view, long row, int col) => _getCellString(view, row, col);

        // ---- Excel import: the query window's own connection (same session/SPID as the window) ----
        // ScriptAndResultsEditorControl.m_connection (IDbConnection, a Microsoft.Data.SqlClient.SqlConnection in SSMS 22),
        // .IsExecuting and SqlScriptEditorControl.IsMultipleServerConnection. Resolved on use; missing means "not available".

        /// <summary>The window's live connection, or null with a reason the user can read.</summary>
        public static System.Data.IDbConnection GetWindowConnection(object editor, out string why)
        {
            why = null;
            if (editor == null) { why = "No query window is active."; return null; }
            if (FindProp(editor.GetType(), "IsExecuting")?.GetValue(editor, null) is bool busy && busy)
            { why = "The query window is running a query. Wait for it to finish."; return null; }
            if (FindProp(editor.GetType(), "IsMultipleServerConnection")?.GetValue(editor, null) is bool multi && multi)
            { why = "This query window is connected to several servers. Use a window connected to one server."; return null; }
            var f = FindField(editor.GetType(), "m_connection");
            if (f == null) { why = "This SSMS version does not expose the query window's connection."; return null; }
            if (!(f.GetValue(editor) is System.Data.IDbConnection conn)) { why = "The query window is not connected. Connect it first."; return null; }
            if (conn.State != System.Data.ConnectionState.Open) { why = "The query window's connection is " + conn.State + ". Run any query to reconnect it, then try again."; return null; }
            return conn;
        }

        /// <summary>True while the window runs a query (or if that cannot be read: be safe).</summary>
        public static bool IsWindowExecuting(object editor) =>
            !(FindProp(editor?.GetType(), "IsExecuting")?.GetValue(editor, null) is bool b) || b;

        private static FieldInfo FindField(Type t, string name)
        {
            for (; t != null; t = t.BaseType) { var f = t.GetField(name, Inst | BindingFlags.DeclaredOnly); if (f != null) return f; }
            return null;
        }

        private static PropertyInfo FindProp(Type t, string name)
        {
            for (; t != null; t = t.BaseType) { var p = t.GetProperty(name, Inst | BindingFlags.DeclaredOnly); if (p != null) return p; }
            return null;
        }

        private static EventInfo FindEvent(Type t, string name)
        {
            for (; t != null; t = t.BaseType) { var e = t.GetEvent(name, Inst | BindingFlags.DeclaredOnly); if (e != null) return e; }
            return null;
        }
    }
}
