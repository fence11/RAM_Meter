using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace RAMMeter
{
    // Estimates how much memory each mod uses. Nothing in Unity/.NET records which mod owns memory, so:
    //  1. Startup: BepInEx logs "Loading [X] (guid)" before each plugin. The memory change between two such
    //     messages is credited to the plugin that was loading. The "___" GUID makes BepInEx load this mod first.
    //  2. Ongoing: textures, meshes and asset bundles are credited to the mod whose code created/loaded them
    //     (found by walking the call stack). Sizes are estimated when the report runs.
    [BepInPlugin(Guid, "RAM Meter", Version)]
    public class Plugin : BaseUnityPlugin
    {
        const string Guid = "___hexium.rammeter";
        const string Version = "1.1.0";

        internal static ManualLogSource Log;

        void Awake()
        {
            Log = Logger;
            Log.LogInfo($"RAM Meter {Version} loading.");
            try { StartupMeter.Start(); }
            catch (Exception e) { Log.LogError($"Could not start the startup measurement: {e}"); }

            var harmony = new Harmony(Guid);
            try { AssetTracker.Patch(harmony); }
            catch (Exception e) { Log.LogError($"Could not start asset tracking: {e}"); }
            try { harmony.CreateClassProcessor(typeof(Command)).Patch(); }
            catch (Exception e) { Log.LogError($"Could not add the memreport console command: {e}"); }
        }
    }

    static class Mem
    {
        static readonly Process self = Process.GetCurrentProcess();

        // Private bytes: memory the game has committed for itself (RAM + page file), the closest thing to "RAM used".
        internal static long Private()
        {
            try { self.Refresh(); return self.PrivateMemorySize64; }
            catch { return 0; }
        }

        internal static long Managed() => GC.GetTotalMemory(false);

        internal static string MB(long bytes) => (bytes / 1048576.0).ToString(bytes != 0 && Math.Abs(bytes) < 10 * 1048576 ? "0.0" : "0") + " MB";
    }

    // Part 1: memory change while each plugin loads (its Awake). Work a mod does later (main menu, world load) is
    // not included here; the asset tracker covers the biggest part of that.
    class StartupMeter : ILogListener
    {
        internal class Entry { public string Name, Guid; public long Private, Managed; }
        internal static readonly List<Entry> Entries = new List<Entry>();
        internal static bool Done;

        static StartupMeter instance;
        string currentName, currentGuid;
        long startPrivate, startManaged;

        internal static void Start()
        {
            instance = new StartupMeter();
            BepInEx.Logging.Logger.Listeners.Add(instance);
        }

        public void LogEvent(object sender, LogEventArgs e)
        {
            if (Done) return;
            try
            {
                var msg = e.Data as string ?? e.Data?.ToString();
                if (msg == null) return;
                bool loading = msg.StartsWith("Loading [");
                bool finished = msg.StartsWith("Chainloader startup complete");
                if (!loading && !finished) return;

                long priv = Mem.Private(), managed = Mem.Managed();
                if (currentName != null)
                    Entries.Add(new Entry { Name = currentName, Guid = currentGuid, Private = priv - startPrivate, Managed = managed - startManaged });

                if (finished)
                {
                    Done = true;
                    currentName = null;
                    Plugin.Log.LogInfo($"Measured startup memory for {Entries.Count} plugins.");
                    return;
                }
                // "Loading [Name 1.2.3] (guid)"
                int close = msg.IndexOf(']');
                currentName = close > 9 ? msg.Substring(9, close - 9) : msg;
                int open = msg.LastIndexOf('(');
                currentGuid = open > 0 ? msg.Substring(open + 1).TrimEnd(')', ' ') : "";
                startPrivate = priv;
                startManaged = managed;
            }
            catch { /* never break logging */ }
        }

        public void Dispose() { }
    }

    // Part 2: textures, meshes and asset bundles, credited to the mod whose code made them.
    static class AssetTracker
    {
        internal class Record { public UnityEngine.Object Obj; public string Owner; }
        internal class BundleRecord { public string Owner, Source; public long Bytes; }

        // Keyed by instance ID: destroyed Unity objects compare equal to each other, so they can't be dictionary keys.
        internal static readonly Dictionary<int, Record> Objects = new Dictionary<int, Record>();
        internal static readonly List<BundleRecord> Bundles = new List<BundleRecord>();
        static readonly HashSet<object> seenBundles = new HashSet<object>(); // overloads call each other: count each bundle once
        static int pruneAt = 4096;

        static readonly Dictionary<Assembly, string> pluginOfAssembly = new Dictionary<Assembly, string>();
        static readonly Assembly ownAssembly = typeof(AssetTracker).Assembly;
        // Libraries that load assets for other mods: credit the mod that called them, if there is one.
        static readonly HashSet<string> libraries = new HashSet<string> { "Jotunn" };

        internal static void Patch(Harmony harmony)
        {
            var objPostfix = new HarmonyMethod(typeof(AssetTracker), nameof(CtorPostfix));
            int ctors = 0;
            foreach (var type in new[] { typeof(Texture2D), typeof(Texture2DArray), typeof(Mesh) })
                foreach (var ctor in AccessTools.GetDeclaredConstructors(type).Where(c => !c.IsStatic))
                {
                    try { harmony.Patch(ctor, postfix: objPostfix); ctors++; }
                    catch (Exception e) { Plugin.Log.LogWarning($"Could not watch {type.Name} constructor: {e.Message}"); }
                }

            // AssetBundle lives in a module this mod doesn't reference, so find it by name.
            int bundleHooks = 0;
            var bundleType = AccessTools.TypeByName("UnityEngine.AssetBundle");
            if (bundleType != null)
            {
                foreach (var m in AccessTools.GetDeclaredMethods(bundleType))
                {
                    string postfix =
                        m.IsStatic && (m.Name == "LoadFromFile" || m.Name == "LoadFromMemory" || m.Name == "LoadFromStream") ? nameof(BundlePostfix) :
                        !m.IsStatic && m.IsPublic && (m.Name == "LoadAsset" || m.Name == "LoadAllAssets" || m.Name == "LoadAssetWithSubAssets") ? nameof(LoadAssetPostfix) : null;
                    if (postfix == null || m.IsGenericMethodDefinition) continue;
                    try { harmony.Patch(m, postfix: new HarmonyMethod(typeof(AssetTracker), postfix)); bundleHooks++; }
                    catch (Exception e) { Plugin.Log.LogWarning($"Could not watch AssetBundle.{m.Name}: {e.Message}"); }
                }
            }
            else Plugin.Log.LogWarning("UnityEngine.AssetBundle not found; asset bundles won't be tracked.");
            Plugin.Log.LogInfo($"Watching {ctors} texture/mesh constructors and {bundleHooks} asset bundle methods.");
        }

        static void CtorPostfix(UnityEngine.Object __instance)
        {
            try
            {
                if (__instance == null) return;
                var owner = Caller();
                if (owner != null) Track(__instance, owner);
            }
            catch { /* never break the game */ }
        }

        static void BundlePostfix(object __result, object[] __args)
        {
            try
            {
                if (__result == null || __args == null || __args.Length == 0 || !seenBundles.Add(__result)) return;
                var owner = Caller();
                if (owner == null) return;
                long bytes = 0;
                string source = "";
                switch (__args[0])
                {
                    case string path: source = Path.GetFileName(path); try { bytes = new FileInfo(path).Length; } catch { } break;
                    case byte[] data: source = "memory"; bytes = data.LongLength; break;
                    case Stream stream: source = "stream"; try { bytes = stream.Length; } catch { } break;
                }
                Bundles.Add(new BundleRecord { Owner = owner, Source = source, Bytes = bytes });
            }
            catch { }
        }

        // Assets inside a bundle are created by Unity itself, not by a constructor, so credit them when a mod loads them.
        static void LoadAssetPostfix(object __result)
        {
            try
            {
                if (__result == null) return;
                var owner = Caller();
                if (owner == null) return;
                if (__result is UnityEngine.Object[] many) foreach (var o in many) TrackAsset(o, owner);
                else TrackAsset(__result as UnityEngine.Object, owner);
            }
            catch { }
        }

        static void TrackAsset(UnityEngine.Object o, string owner)
        {
            if (o == null) return;
            switch (o)
            {
                case Texture t: Track(t, owner); break;
                case Mesh m: Track(m, owner); break;
                case Material mat: TrackMaterial(mat, owner); break;
                case Sprite s: if (s.texture) Track(s.texture, owner); break;
                case GameObject go:
                    foreach (var r in go.GetComponentsInChildren<Renderer>(true))
                    {
                        foreach (var mat in r.sharedMaterials) TrackMaterial(mat, owner);
                        if (r is SkinnedMeshRenderer smr && smr.sharedMesh) Track(smr.sharedMesh, owner);
                    }
                    foreach (var mf in go.GetComponentsInChildren<MeshFilter>(true))
                        if (mf.sharedMesh) Track(mf.sharedMesh, owner);
                    break;
            }
        }

        static void TrackMaterial(Material mat, string owner)
        {
            if (mat == null) return;
            foreach (var prop in mat.GetTexturePropertyNames())
            {
                var t = mat.GetTexture(prop);
                if (t) Track(t, owner);
            }
        }

        // First owner wins: an asset shared by two mods is counted once.
        static void Track(UnityEngine.Object o, string owner)
        {
            int id = o.GetInstanceID();
            if (Objects.ContainsKey(id)) return;
            Objects[id] = new Record { Obj = o, Owner = owner };
            if (Objects.Count >= pruneAt) { Prune(); pruneAt = Math.Max(4096, Objects.Count * 2); }
        }

        internal static void Prune()
        {
            foreach (var id in Objects.Where(kv => kv.Value.Obj == null).Select(kv => kv.Key).ToList()) Objects.Remove(id);
        }

        // The first mod on the call stack (skipping this mod, Unity, Valheim, Harmony and libraries like Jotunn when
        // a mod called them). Null when no mod is involved, i.e. the game's own objects.
        static string Caller()
        {
            string library = null;
            foreach (var frame in new StackTrace(2, false).GetFrames() ?? new StackFrame[0])
            {
                var asm = frame.GetMethod()?.DeclaringType?.Assembly;
                if (asm == null || asm == ownAssembly) continue;
                var plugin = PluginOf(asm);
                if (plugin == null) continue;
                if (!libraries.Contains(plugin)) return plugin;
                library = library ?? plugin;
            }
            return library;
        }

        static string PluginOf(Assembly asm)
        {
            if (pluginOfAssembly.TryGetValue(asm, out var name)) return name;
            name = null;
            try
            {
                if (!asm.IsDynamic)
                {
                    Type[] types;
                    try { types = asm.GetTypes(); }
                    catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                    foreach (var t in types)
                    {
                        var attr = (BepInPlugin)Attribute.GetCustomAttribute(t, typeof(BepInPlugin), false);
                        if (attr != null) { name = attr.Name; break; }
                    }
                }
            }
            catch { }
            pluginOfAssembly[asm] = name;
            return name;
        }
    }

    static class Sizes
    {
        internal static long Of(UnityEngine.Object o)
        {
            switch (o)
            {
                case Texture2D t: return Texture(t.width, t.height, 1, t.format, t.mipmapCount) * (t.isReadable ? 2 : 1);
                case Texture2DArray a: return Texture(a.width, a.height, a.depth, a.format, a.mipmapCount) * (a.isReadable ? 2 : 1);
                case Mesh m: return Mesh(m);
                default: return 0;
            }
        }

        // Readable textures also keep a CPU copy, hence the x2 above.
        static long Texture(int w, int h, int layers, TextureFormat f, int mips)
        {
            double bytes = (double)w * h * layers * BytesPerPixel(f);
            if (mips > 1) bytes *= 4.0 / 3.0;
            return (long)bytes;
        }

        static double BytesPerPixel(TextureFormat f)
        {
            switch (f)
            {
                case TextureFormat.DXT1: case TextureFormat.DXT1Crunched: case TextureFormat.BC4:
                case TextureFormat.ETC_RGB4: case TextureFormat.ETC2_RGB: case TextureFormat.EAC_R:
                    return 0.5;
                case TextureFormat.DXT5: case TextureFormat.DXT5Crunched: case TextureFormat.BC5: case TextureFormat.BC6H:
                case TextureFormat.BC7: case TextureFormat.ETC2_RGBA8: case TextureFormat.Alpha8: case TextureFormat.R8:
                    return 1;
                case TextureFormat.R16: case TextureFormat.RHalf: case TextureFormat.RG16: case TextureFormat.RGB565:
                case TextureFormat.RGBA4444: case TextureFormat.ARGB4444:
                    return 2;
                case TextureFormat.RGBAHalf: case TextureFormat.RGFloat: return 8;
                case TextureFormat.RGBAFloat: return 16;
                default: return 4; // RGBA32, ARGB32, RGB24 (stored as 4 bytes on the GPU), RFloat, RGHalf, ...
            }
        }

        static long Mesh(Mesh m)
        {
            long bytes = 0;
            for (int s = 0; s < m.vertexBufferCount; s++) bytes += (long)m.GetVertexBufferStride(s) * m.vertexCount;
            int indexSize = m.indexFormat == UnityEngine.Rendering.IndexFormat.UInt32 ? 4 : 2;
            for (int i = 0; i < m.subMeshCount; i++) bytes += (long)m.GetIndexCount(i) * indexSize;
            return bytes * (m.isReadable ? 2 : 1);
        }
    }

    [HarmonyPatch(typeof(Terminal), "InitTerminal")]
    static class Command
    {
        static bool registered;

        static void Postfix()
        {
            if (registered) return;
            try
            {
                new Terminal.ConsoleCommand("memreport", "[RAM Meter] Estimated memory per mod: 'memreport' top 10, 'memreport N' top N, 'memreport all' every mod", args =>
                {
                    try
                    {
                        var arg = args.Args != null && args.Args.Length > 1 ? args.Args[1].Trim() : "";
                        int? limit;
                        if (arg == "") limit = 10;
                        else if (arg.Equals("all", StringComparison.OrdinalIgnoreCase)) limit = null;
                        else if (int.TryParse(arg, out var n) && n > 0) limit = n;
                        else { args.Context?.AddString("Usage: memreport | memreport all | memreport <number>"); return; }

                        var lines = Report.Build(limit);
                        // Same lines to the log: BepInEx mirrors the log in its console window.
                        Plugin.Log.LogInfo("\n" + string.Join("\n", lines));
                        foreach (var line in lines) args.Context?.AddString(line);
                    }
                    catch (Exception e) { Plugin.Log.LogError($"memreport failed: {e}"); args.Context?.AddString("memreport failed, see log."); }
                });
                registered = true;
                Plugin.Log.LogInfo("Console command memreport registered.");
            }
            catch (Exception e) { Plugin.Log.LogError($"Could not register memreport: {e}"); }
        }
    }

    static class Report
    {
        class Row { public string Name; public long Startup, StartupManaged, Tex, Mesh, Bundle; public int TexN, MeshN, BundleN; }

        // limit: number of mods to list, null for all.
        internal static List<string> Build(int? limit)
        {
            AssetTracker.Prune();
            var rows = new Dictionary<string, Row>();
            Row Get(string name) => rows.TryGetValue(name, out var r) ? r : rows[name] = new Row { Name = name };

            foreach (var e in StartupMeter.Entries)
            {
                // "Name 1.2.3" -> "Name", to match the plugin names used by the asset tracker.
                int space = e.Name.LastIndexOf(' ');
                var row = Get(space > 0 ? e.Name.Substring(0, space) : e.Name);
                row.Startup += e.Private; row.StartupManaged += e.Managed;
            }
            foreach (var rec in AssetTracker.Objects.Values)
            {
                var row = Get(rec.Owner);
                long size;
                try { size = Sizes.Of(rec.Obj); } catch { continue; }
                if (rec.Obj is Mesh) { row.Mesh += size; row.MeshN++; } else { row.Tex += size; row.TexN++; }
            }
            foreach (var b in AssetTracker.Bundles) { var row = Get(b.Owner); row.Bundle += b.Bytes; row.BundleN++; }

            var sorted = rows.Values.OrderByDescending(Total).ToList();
            var shown = limit.HasValue ? sorted.Take(limit.Value).ToList() : sorted;
            var lines = new List<string>
            {
                $"RAM Meter: game uses {Mem.MB(Mem.Private())} (private bytes), managed heap {Mem.MB(Mem.Managed())}.",
                "Estimates only. Total = memory used while the mod started up + textures + meshes it created or loaded since launch (textures sit mostly in video memory; some overlap is possible).",
                StartupMeter.Done ? "" : "Startup measurement incomplete (RAM Meter did not load first?).",
                $"{"Mod",-36} {"Total",9} {"Textures",16} {"Meshes",16} {"Bundles",14}",
                new string('-', 95)
            };
            foreach (var r in shown)
            {
                lines.Add($"{Trim(r.Name, 36),-36} {Mem.MB(Total(r)),9} " +
                          $"{Mem.MB(r.Tex) + " (" + r.TexN + ")",16} {Mem.MB(r.Mesh) + " (" + r.MeshN + ")",16} " +
                          $"{(r.BundleN > 0 ? Mem.MB(r.Bundle) + " (" + r.BundleN + ")" : "-"),14}");
            }
            lines.Add(shown.Count < sorted.Count
                ? $"Showing top {shown.Count} of {sorted.Count} mods. 'memreport all' for every mod, 'memreport <number>' for the top N."
                : $"Showing all {sorted.Count} mods.");
            return lines;
        }

        // Startup can be negative when the game freed memory while a mod loaded; don't let that hide its assets.
        static long Total(Row r) => Math.Max(0, r.Startup) + r.Tex + r.Mesh;

        static string Trim(string s, int n) => s.Length <= n ? s : s.Substring(0, n - 1) + "…";
    }
}
