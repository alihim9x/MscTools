using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace ElementCoordinateExtractor.Services
{
    /// <summary>
    /// Nạp các DLL phụ thuộc (vd. HelixToolkit.Wpf) được nhúng sẵn trong MscTool.dll,
    /// để bộ cài và Add-In Manager vẫn chỉ cần một file MscTool.dll.
    /// Tài nguyên nhúng có tên "MscTool.Embedded.&lt;AssemblyName&gt;.dll" (khai báo trong MscTools.csproj).
    /// </summary>
    internal static class EmbeddedAssemblyLoader
    {
        private const string ResourcePrefix = "MscTool.Embedded.";
        private static readonly object Sync = new();
        private static readonly Dictionary<string, Assembly> Loaded = new(StringComparer.OrdinalIgnoreCase);
        private static HashSet<string>? _embeddedNames;
        private static bool _registered;

        public static void Register()
        {
            lock (Sync)
            {
                if (_registered) return;
                _registered = true;

                var self = typeof(EmbeddedAssemblyLoader).Assembly;
                _embeddedNames = new HashSet<string>(
                    self.GetManifestResourceNames()
                        .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        .Select(n => n.Substring(ResourcePrefix.Length, n.Length - ResourcePrefix.Length - 4)),
                    StringComparer.OrdinalIgnoreCase);

                var ctx = AssemblyLoadContext.GetLoadContext(self);
                if (ctx != null)
                {
                    ctx.Resolving += (c, name) => Resolve(c, name);
                }
                AppDomain.CurrentDomain.AssemblyResolve += (_, e) => Resolve(ctx, new AssemblyName(e.Name));
            }
        }

        private static Assembly? Resolve(AssemblyLoadContext? ctx, AssemblyName name)
        {
            string? simple = name.Name;
            if (simple == null || _embeddedNames == null || !_embeddedNames.Contains(simple)) return null;

            lock (Sync)
            {
                if (Loaded.TryGetValue(simple, out var cached)) return cached;

                var self = typeof(EmbeddedAssemblyLoader).Assembly;
                try
                {
                    using var stream = self.GetManifestResourceStream(ResourcePrefix + simple + ".dll");
                    if (stream == null) return null;
                    var asm = (ctx ?? AssemblyLoadContext.Default).LoadFromStream(stream);
                    Loaded[simple] = asm;
                    FenderLog.Info($"Đã nạp DLL nhúng {asm.FullName}");
                    return asm;
                }
                catch (Exception ex)
                {
                    FenderLog.Write($"EmbeddedAssemblyLoader: không nạp được {simple}", ex);
                    return null;
                }
            }
        }
    }
}
