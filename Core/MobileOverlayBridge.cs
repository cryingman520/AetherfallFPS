using System;
using System.Collections.Generic;
using System.Reflection;
using MonoMod.RuntimeDetour;
using Terraria;

namespace AetherfallFPS.Core
{
    /// <summary>
    /// Safely suppresses tMLMobile's managed touch-control overlay drawing ONLY while Aetherfall 3D mode is active
    /// (and player chat is closed), without touching raw TouchPanel input, Android system files, or other mods.
    /// Guarantees full restoration on 3D exit and mod unload.
    /// </summary>
    public sealed class MobileOverlayBridge : IDisposable
    {
        private static readonly string[] TargetTypeKeywords =
        {
            "touch", "control", "overlay", "virtual", "stick", "joystick", "button",
            "gamepad", "mobileui", "mobilehud", "hud", "topbar", "quickbar", "cursor", "reticle"
        };

        private static readonly string[] ExcludedKeywords =
        {
            "chat", "console", "keyboard", "ime", "textinput", "inputmanager",
            "touchpanel", "sdl", "boot", "shim", "audio", "sound", "net", "steam", "config", "setting"
        };

        private static readonly string[] VisibilityFlagKeywords =
        {
            "visible", "showoverlay", "showcontrols", "drawcontrols", "drawoverlay", "hudvisible", "controlsvisible"
        };

        private static readonly string[] HideFlagKeywords =
        {
            "hideoverlay", "hidecontrols", "suppressdraw", "suppressoverlay"
        };

        private readonly List<Hook> _drawHooks = new();
        private readonly List<StaticBoolRestore> _staticBoolRestores = new();

        private bool _probed;
        private bool _flagsApplied;

        public static bool ShouldSuppressOverlay =>
            AetherfallState.IsActive && !Main.drawingPlayerChat && !Main.gameMenu;

        public int ActiveHookCount => _drawHooks.Count;
        public int DiscoveredOverlayTypeCount { get; private set; }

        private struct StaticBoolRestore
        {
            public MemberInfo Member;
            public bool HasSnapshot;
            public bool OriginalValue;
            public bool SuppressValue;
        }

        public void EnsureAttached()
        {
            if (_probed)
                return;

            _probed = true;

            try
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                var discoveredSummary = new List<string>();
                var hookedSummary = new List<string>();

                for (int a = 0; a < assemblies.Length; a++)
                {
                    Assembly asm = assemblies[a];
                    string asmName = asm.GetName().Name ?? string.Empty;
                    if (!asmName.Contains("TmlMobile", StringComparison.OrdinalIgnoreCase))
                        continue;

                    Type[] types;
                    try
                    {
                        types = asm.GetTypes();
                    }
                    catch (ReflectionTypeLoadException rtle)
                    {
                        types = rtle.Types;
                    }
                    catch
                    {
                        continue;
                    }

                    if (types == null)
                        continue;

                    for (int t = 0; t < types.Length; t++)
                    {
                        Type type = types[t];
                        if (type == null || type.IsGenericTypeDefinition || type.IsInterface)
                            continue;

                        string fullName = type.FullName ?? type.Name;
                        if (ContainsAny(fullName, ExcludedKeywords))
                            continue;

                        bool isMobileUiNamespace = fullName.Contains("MobileUI", StringComparison.OrdinalIgnoreCase);
                        bool matchesKeyword = ContainsAny(fullName, TargetTypeKeywords);
                        if (!isMobileUiNamespace && !matchesKeyword)
                            continue;

                        DiscoveredOverlayTypeCount++;
                        if (discoveredSummary.Count < 18)
                        {
                            discoveredSummary.Add(BuildTypeDiagSummary(type));
                        }

                        TryAttachDrawHooks(type, hookedSummary);
                        TryRecordVisibilityFlags(type);
                    }
                }

                global::AetherfallFPS.AetherfallFPS.LogDiag(
                    $"MobileOverlayBridge scan: {DiscoveredOverlayTypeCount} candidate types, {_drawHooks.Count} draw hooks, {_staticBoolRestores.Count} static flags.");

                if (discoveredSummary.Count > 0)
                {
                    global::AetherfallFPS.AetherfallFPS.LogDiag(
                        $"MobileOverlayBridge types: {string.Join(" | ", discoveredSummary)}");
                }

                if (hookedSummary.Count > 0)
                {
                    global::AetherfallFPS.AetherfallFPS.LogDiag(
                        $"MobileOverlayBridge hooked: {string.Join(", ", hookedSummary)}");
                }
            }
            catch (Exception ex)
            {
                global::AetherfallFPS.AetherfallFPS.LogDiag(
                    $"MobileOverlayBridge probe warning: {ex.GetType().Name}: {ex.Message}");
            }
        }

        public void SyncSuppressionState()
        {
            bool suppress = ShouldSuppressOverlay;
            if (suppress == _flagsApplied)
                return;

            if (!suppress)
            {
                RestoreAll();
                return;
            }

            // Snapshot this entry, not the first probe: controls can change in 2D or chat.
            // Read all flags before writing any; properties can alias fields.
            for (int i = 0; i < _staticBoolRestores.Count; i++)
            {
                var entry = _staticBoolRestores[i];
                entry.HasSnapshot = TryReadStaticBool(entry.Member, out entry.OriginalValue);
                _staticBoolRestores[i] = entry;
            }

            _flagsApplied = true;
            for (int i = 0; i < _staticBoolRestores.Count; i++)
            {
                var entry = _staticBoolRestores[i];
                if (entry.HasSnapshot)
                    TryWriteStaticBool(entry.Member, entry.SuppressValue);
            }
        }

        public void RestoreAll()
        {
            if (!_flagsApplied)
                return;

            _flagsApplied = false;
            for (int i = 0; i < _staticBoolRestores.Count; i++)
            {
                var entry = _staticBoolRestores[i];
                if (entry.HasSnapshot)
                    TryWriteStaticBool(entry.Member, entry.OriginalValue);
            }
        }

        private void TryAttachDrawHooks(Type type, List<string> hookedSummary)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            MethodInfo[] methods;
            try
            {
                methods = type.GetMethods(flags);
            }
            catch
            {
                return;
            }

            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m == null || m.IsAbstract || m.IsGenericMethod || m.IsSpecialName)
                    continue;
                if (m.ReturnType != typeof(void))
                    continue;

                string name = m.Name;
                bool isDrawMethod =
                    name.StartsWith("Draw", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("Render", StringComparison.OrdinalIgnoreCase);

                if (!isDrawMethod || ContainsAny(name, ExcludedKeywords))
                    continue;

                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length > 2)
                    continue;

                bool safeParams = true;
                for (int p = 0; p < ps.Length; p++)
                {
                    Type pt = ps[p].ParameterType;
                    if (ps[p].IsOut || pt.IsByRef || pt.IsPointer || pt.IsByRefLike || typeof(Delegate).IsAssignableFrom(pt))
                    {
                        safeParams = false;
                        break;
                    }
                }

                if (!safeParams)
                    continue;

                Hook hook = CreateVoidGuardHook(m, ps);
                if (hook != null)
                {
                    _drawHooks.Add(hook);
                    if (hookedSummary.Count < 24)
                        hookedSummary.Add($"{type.Name}.{m.Name}({ps.Length})");
                }
            }
        }

        private void TryRecordVisibilityFlags(Type type)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;

            try
            {
                PropertyInfo[] props = type.GetProperties(flags);
                for (int i = 0; i < props.Length; i++)
                {
                    PropertyInfo prop = props[i];
                    if (prop.PropertyType != typeof(bool) || !prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length != 0)
                        continue;

                    if (TryClassifyBoolFlag(prop.Name, out bool suppressVal))
                    {
                        _staticBoolRestores.Add(new StaticBoolRestore
                        {
                            Member = prop,
                            SuppressValue = suppressVal
                        });
                    }
                }

                FieldInfo[] fields = type.GetFields(flags);
                for (int i = 0; i < fields.Length; i++)
                {
                    FieldInfo field = fields[i];
                    if (field.FieldType != typeof(bool) || field.IsInitOnly || field.IsLiteral)
                        continue;

                    if (TryClassifyBoolFlag(field.Name, out bool suppressVal))
                    {
                        _staticBoolRestores.Add(new StaticBoolRestore
                        {
                            Member = field,
                            SuppressValue = suppressVal
                        });
                    }
                }
            }
            catch
            {
                // Ignore inaccessible static members.
            }
        }

        private static bool TryClassifyBoolFlag(string memberName, out bool suppressValue)
        {
            suppressValue = false;
            if (ContainsAny(memberName, ExcludedKeywords))
                return false;

            if (ContainsAny(memberName, VisibilityFlagKeywords))
            {
                suppressValue = false;
                return true;
            }

            if (ContainsAny(memberName, HideFlagKeywords))
            {
                suppressValue = true;
                return true;
            }

            return false;
        }

        private static bool TryReadStaticBool(MemberInfo member, out bool value)
        {
            try
            {
                object result = member is PropertyInfo prop ? prop.GetValue(null) :
                    member is FieldInfo field ? field.GetValue(null) : null;
                if (result is bool current)
                {
                    value = current;
                    return true;
                }
            }
            catch
            {
                // An unreadable member cannot be safely changed and restored.
            }
            value = false;
            return false;
        }

        private static void TryWriteStaticBool(MemberInfo member, bool value)
        {
            try
            {
                if (member is PropertyInfo prop)
                    prop.SetValue(null, value);
                else if (member is FieldInfo field)
                    field.SetValue(null, value);
            }
            catch
            {
                // Ignore runtime write restrictions.
            }
        }

        private static Hook CreateVoidGuardHook(MethodInfo method, ParameterInfo[] ps)
        {
            try
            {
                if (method.IsStatic)
                {
                    if (ps.Length == 0)
                        return CreateStaticHook0(method);

                    if (ps.Length == 1)
                    {
                        MethodInfo factory = typeof(MobileOverlayBridge)
                            .GetMethod(nameof(CreateStaticHook1), BindingFlags.NonPublic | BindingFlags.Static)!
                            .MakeGenericMethod(ps[0].ParameterType);
                        return (Hook)factory.Invoke(null, new object[] { method });
                    }

                    if (ps.Length == 2)
                    {
                        MethodInfo factory = typeof(MobileOverlayBridge)
                            .GetMethod(nameof(CreateStaticHook2), BindingFlags.NonPublic | BindingFlags.Static)!
                            .MakeGenericMethod(ps[0].ParameterType, ps[1].ParameterType);
                        return (Hook)factory.Invoke(null, new object[] { method });
                    }
                }
                else
                {
                    Type selfType = method.DeclaringType;
                    if (selfType == null || selfType.IsValueType)
                        return null;

                    if (ps.Length == 0)
                    {
                        MethodInfo factory = typeof(MobileOverlayBridge)
                            .GetMethod(nameof(CreateInstanceHook0), BindingFlags.NonPublic | BindingFlags.Static)!
                            .MakeGenericMethod(selfType);
                        return (Hook)factory.Invoke(null, new object[] { method });
                    }

                    if (ps.Length == 1)
                    {
                        MethodInfo factory = typeof(MobileOverlayBridge)
                            .GetMethod(nameof(CreateInstanceHook1), BindingFlags.NonPublic | BindingFlags.Static)!
                            .MakeGenericMethod(selfType, ps[0].ParameterType);
                        return (Hook)factory.Invoke(null, new object[] { method });
                    }

                    if (ps.Length == 2)
                    {
                        MethodInfo factory = typeof(MobileOverlayBridge)
                            .GetMethod(nameof(CreateInstanceHook2), BindingFlags.NonPublic | BindingFlags.Static)!
                            .MakeGenericMethod(selfType, ps[0].ParameterType, ps[1].ParameterType);
                        return (Hook)factory.Invoke(null, new object[] { method });
                    }
                }
            }
            catch
            {
                // Skip methods whose runtime signature cannot be detoured cleanly.
            }

            return null;
        }

        private static Hook CreateStaticHook0(MethodInfo method)
        {
            Action<Action> detour = orig =>
            {
                if (!ShouldSuppressOverlay)
                    orig();
            };
            return new Hook(method, detour);
        }

        private static Hook CreateStaticHook1<T1>(MethodInfo method)
        {
            Action<Action<T1>, T1> detour = (orig, a1) =>
            {
                if (!ShouldSuppressOverlay)
                    orig(a1);
            };
            return new Hook(method, detour);
        }

        private static Hook CreateStaticHook2<T1, T2>(MethodInfo method)
        {
            Action<Action<T1, T2>, T1, T2> detour = (orig, a1, a2) =>
            {
                if (!ShouldSuppressOverlay)
                    orig(a1, a2);
            };
            return new Hook(method, detour);
        }

        private static Hook CreateInstanceHook0<TSelf>(MethodInfo method)
        {
            Action<Action<TSelf>, TSelf> detour = (orig, self) =>
            {
                if (!ShouldSuppressOverlay)
                    orig(self);
            };
            return new Hook(method, detour);
        }

        private static Hook CreateInstanceHook1<TSelf, T1>(MethodInfo method)
        {
            Action<Action<TSelf, T1>, TSelf, T1> detour = (orig, self, a1) =>
            {
                if (!ShouldSuppressOverlay)
                    orig(self, a1);
            };
            return new Hook(method, detour);
        }

        private static Hook CreateInstanceHook2<TSelf, T1, T2>(MethodInfo method)
        {
            Action<Action<TSelf, T1, T2>, TSelf, T1, T2> detour = (orig, self, a1, a2) =>
            {
                if (!ShouldSuppressOverlay)
                    orig(self, a1, a2);
            };
            return new Hook(method, detour);
        }

        private static string BuildTypeDiagSummary(Type type)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            var parts = new List<string>(6);

            try
            {
                foreach (MethodInfo m in type.GetMethods(flags))
                {
                    if (m.Name.StartsWith("Draw", StringComparison.OrdinalIgnoreCase) ||
                        m.Name.StartsWith("Render", StringComparison.OrdinalIgnoreCase))
                    {
                        parts.Add($"{m.Name}({m.GetParameters().Length})");
                        if (parts.Count >= 4)
                            break;
                    }
                }
            }
            catch
            {
                // Ignore reflection errors during summary formatting.
            }

            return parts.Count > 0 ? $"{type.FullName}[{string.Join(",", parts)}]" : type.FullName;
        }

        private static bool ContainsAny(string text, string[] keywords)
        {
            if (string.IsNullOrEmpty(text))
                return false;

            for (int i = 0; i < keywords.Length; i++)
            {
                if (text.Contains(keywords[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public void Dispose()
        {
            RestoreAll();

            for (int i = 0; i < _drawHooks.Count; i++)
            {
                try
                {
                    _drawHooks[i]?.Dispose();
                }
                catch
                {
                    // Ignore teardown exceptions on mod unload.
                }
            }

            _drawHooks.Clear();
            _staticBoolRestores.Clear();
            _probed = false;
            DiscoveredOverlayTypeCount = 0;
        }
    }
}
