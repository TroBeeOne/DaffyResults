using System;
using System.Linq;
using System.Reflection;

namespace ResultsHistorySpike
{
    /// <summary>Small reflection helpers for reaching SSMS internals. Every miss throws MissingMemberException with the name.</summary>
    internal static class R
    {
        private const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        public static object Field(object o, string name)
        {
            for (var t = o.GetType(); t != null; t = t.BaseType)
            {
                var f = t.GetField(name, All | BindingFlags.DeclaredOnly);
                if (f != null) return f.GetValue(o);
            }
            throw new MissingFieldException(o.GetType().FullName, name);
        }

        public static object Prop(object o, string name)
        {
            for (var t = o.GetType(); t != null; t = t.BaseType)
            {
                var p = t.GetProperty(name, All | BindingFlags.DeclaredOnly);
                if (p != null) return p.GetValue(o, null);
            }
            throw new MissingMemberException(o.GetType().FullName, name);
        }

        public static void SetProp(object o, string name, object value)
        {
            for (var t = o.GetType(); t != null; t = t.BaseType)
            {
                var p = t.GetProperty(name, All | BindingFlags.DeclaredOnly);
                if (p != null) { p.SetValue(o, value, null); return; }
            }
            throw new MissingMemberException(o.GetType().FullName, name);
        }

        public static object Call(object o, string name, params object[] args)
        {
            for (var t = o.GetType(); t != null; t = t.BaseType)
            {
                var m = t.GetMethods(All | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(x => x.Name == name && x.GetParameters().Length == args.Length);
                if (m != null) return m.Invoke(o, args);
            }
            throw new MissingMethodException(o.GetType().FullName, name);
        }

        public static EventInfo Event(object o, string name)
        {
            for (var t = o.GetType(); t != null; t = t.BaseType)
            {
                var e = t.GetEvent(name, All | BindingFlags.DeclaredOnly);
                if (e != null) return e;
            }
            throw new MissingMemberException(o.GetType().FullName, name);
        }

        public static bool IsOrDerivesFrom(object o, string fullTypeName)
        {
            for (var t = o?.GetType(); t != null; t = t.BaseType)
                if (t.FullName == fullTypeName) return true;
            return false;
        }

        public static string TypeChain(object o)
        {
            if (o == null) return "<null>";
            var names = new System.Collections.Generic.List<string>();
            for (var t = o.GetType(); t != null && t != typeof(object); t = t.BaseType) names.Add(t.Name);
            return string.Join(" : ", names);
        }
    }
}
