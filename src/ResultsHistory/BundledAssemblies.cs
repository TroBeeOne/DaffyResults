using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace ResultsHistory
{
    /// <summary>
    /// Binding redirects for libraries shipped in the extension's folder, which a VSIX can't put in a .config file.
    /// Parquet.dll was built against Snappier 1.3.0.0; the extension ships the fixed 1.3.3 (GHSA-pggp-6c3x-2xmx),
    /// and Snappier is strong-named, so the request for 1.3.0.0 fails. Only then (AssemblyResolve runs only after
    /// normal loading failed) is it answered with our copy. Nothing else is touched: only the names listed here,
    /// only with the same public key token, and only for an older version than the one shipped.
    /// </summary>
    internal static class BundledAssemblies
    {
        private static readonly string[] Names = { "Snappier" };
        private static bool _registered;

        public static void Register()
        {
            if (_registered) return;
            _registered = true;
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        }

        private static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            try
            {
                var wanted = new AssemblyName(args.Name);
                if (!Names.Contains(wanted.Name, StringComparer.OrdinalIgnoreCase)) return null;
                string folder = Path.GetDirectoryName(typeof(BundledAssemblies).Assembly.Location);
                string path = Path.Combine(folder ?? "", wanted.Name + ".dll");
                if (!File.Exists(path)) return null;
                var shipped = AssemblyName.GetAssemblyName(path);
                if (wanted.Version != null && wanted.Version > shipped.Version) return null;
                var wantedToken = wanted.GetPublicKeyToken();
                if (wantedToken != null && wantedToken.Length > 0 && !wantedToken.SequenceEqual(shipped.GetPublicKeyToken() ?? new byte[0])) return null;
                Log.Info($"loading {shipped.Name} {shipped.Version} from the extension folder for a request for {wanted.Version}");
                return Assembly.LoadFrom(path);
            }
            catch (Exception ex) { Log.Error("AssemblyResolve " + args.Name, ex); return null; }
        }
    }
}
