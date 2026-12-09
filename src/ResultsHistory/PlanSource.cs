using System;
using System.Reflection;

namespace ResultsHistory
{
    /// <summary>
    /// Reads the execution plan XML SSMS is showing for a query window (SPIKE).
    /// Path (SSMS 22 SQLEditors.dll): DisplaySQLResultsControl.m_showPlanPage (ShowPlanTabPage)
    ///   .ShowPlanControl (ShowPlanControl) .GetShowPlanXml() - the method behind "Show Execution Plan XML...".
    /// Read-only; returns null with a reason when there is no plan or a member is missing.
    /// </summary>
    internal static class PlanSource
    {
        private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        public static string TryGetPlanXml(object editor, out string why)
        {
            why = null;
            try
            {
                var rc = Field(editor, "m_sqlResultsControl");
                if (rc == null) { why = "no results control"; return null; }
                var page = Field(rc, "m_showPlanPage");
                if (page == null) { why = "no execution plan tab"; return null; }
                var control = Prop(page, "ShowPlanControl");
                if (control == null) { why = "no plan control"; return null; }
                var m = FindMethod(control.GetType(), "GetShowPlanXml");
                if (m == null) { why = "GetShowPlanXml not found"; return null; }
                var xml = m.Invoke(control, null) as string;
                if (string.IsNullOrEmpty(xml)) { why = "plan control is empty"; return null; }
                return xml;
            }
            catch (TargetInvocationException ex) { why = "GetShowPlanXml threw " + ex.InnerException?.GetType().Name + ": " + ex.InnerException?.Message; return null; }
            catch (Exception ex) { why = ex.GetType().Name + ": " + ex.Message; return null; }
        }

        private static object Field(object o, string name)
        {
            for (var t = o?.GetType(); t != null; t = t.BaseType) { var f = t.GetField(name, Inst | BindingFlags.DeclaredOnly); if (f != null) return f.GetValue(o); }
            return null;
        }
        private static object Prop(object o, string name)
        {
            for (var t = o?.GetType(); t != null; t = t.BaseType) { var p = t.GetProperty(name, Inst | BindingFlags.DeclaredOnly); if (p != null) return p.GetValue(o, null); }
            return null;
        }
        private static MethodInfo FindMethod(Type t, string name)
        {
            for (; t != null; t = t.BaseType) { var m = t.GetMethod(name, Inst | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null); if (m != null) return m; }
            return null;
        }
    }
}
