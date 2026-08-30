using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Hex.UI;
using Hex.UI.GeneralKit;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace OldenEraCustomLanguage
{
    // ======================================================================
    // Olden Era – Custom Language
    //
    // Adds one custom language as a real, selectable entry in the in-game
    // Settings > Language dropdown, and directly edits the game's own
    // already-loaded localization data so its own unmodified lookup logic
    // returns your translation from then on -- see README.md for the full
    // background and known limitations.
    //
    // This game is Early Access and obfuscated. BepInEx's deobfuscation
    // pack names classes and members by a hash of their structure rather
    // than their real names, so a game update that changes a class's shape
    // regenerates that hash and silently breaks any hardcoded reference to
    // the old one. To stay resilient to that, nothing here hardcodes those
    // generated names -- DiscoverGameTypes() finds each needed class at
    // startup by its distinctive structural fingerprint instead. If a
    // future update changes something enough that a fingerprint no longer
    // matches, the affected feature logs a warning and disables itself
    // rather than crashing the whole plugin.
    // ======================================================================
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class Plugin : BasePlugin
    {
        public const string PluginGuid = "yourname.oldenera.customlanguage";
        public const string PluginName = "Olden Era Custom Language";
        public const string PluginVersion = "1.1.0";

        internal static ManualLogSource Log;

        private static readonly string PluginFolder =
            Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? ".";
        private static readonly string LangRootFolder = Path.Combine(PluginFolder, "lang");
        private static readonly string PersistenceMarkerPath = Path.Combine(PluginFolder, "selected_language.marker");

        // Discovered at startup from the lang/ folder -- see
        // TryDiscoverCustomLanguage below. Empty until Load() runs.
        private static string _customLanguageCode = "";
        private static string _customLanguageDisplayName = "";
        private static bool _customLanguageActive = false;

        // True once the user has explicitly picked the custom language via
        // its dropdown entry, false once they explicitly pick a real
        // language instead.
        private static bool _userSelectedCustomLanguage = false;

        // Settings' "Confirm" button re-fires the dropdown's own selection
        // callback with whatever the game itself considers the "real"
        // saved language (since it never recognizes our custom identifier
        // as valid) -- not a genuine user action. This window lets that
        // immediate follow-up call be recognized and ignored, while a
        // later, deliberate switch away still works normally. Generous on
        // purpose: someone adjusting several settings before confirming
        // shouldn't accidentally lose the selection.
        private static DateTime _lastCustomLanguageSelectionTime = DateTime.MinValue;
        private static readonly TimeSpan ConfirmGracePeriod = TimeSpan.FromMinutes(2);

        private static Dictionary<string, string> _translationsBySid = new();

        // Built live during mutation (see ApplyTranslationsToGameData),
        // capturing each sid's original text immediately before it's
        // overwritten. Used for a one-time sweep of already-visible text
        // elements, since UI text is queried once (likely at construction)
        // and doesn't get re-queried after the underlying data changes.
        private static readonly Dictionary<string, string> _translationsByEnglishText = new();

        // Discovered game types/members, resolved once at Load() (or
        // lazily on first use for the live bxp instance) and cached. Any
        // of these can legitimately end up empty if a game update changed
        // that class's shape enough that its fingerprint no longer
        // matches -- every consumer checks and logs a warning rather than
        // crashing.
        private static List<MethodInfo> _switchMethods = new();
        private static Type _bxpType;
        private static object _bxpInstance;

        // More than one entry because two accessors matching the expected
        // shape can point to genuinely different dictionary instances
        // (not always a simple backing-field/wrapper pair) -- mutating
        // every match found guarantees whichever one the game actually
        // displays from gets the correct data.
        private static readonly List<(PropertyInfo dictProp, PropertyInfo textProp)> _bxqTargets = new();

        public override void Load()
        {
            Log = base.Log;

            if (!TryDiscoverCustomLanguage(out _customLanguageCode, out _customLanguageDisplayName))
            {
                Log.LogWarning(
                    $"No custom language found under {LangRootFolder}. This plugin will stay idle. " +
                    "See README.md -- you need a folder like lang/finnish/ with a displayname.txt " +
                    "and a texts/ subfolder containing your translated *.json files.");
                return;
            }

            _translationsBySid = LoadSidTextMap(Path.Combine(LangRootFolder, _customLanguageCode, "texts"));

            DiscoverGameTypes();

            var harmony = new Harmony(PluginGuid);
            harmony.PatchAll(typeof(Plugin).Assembly);

            Log.LogInfo($"{PluginName} loaded. Custom language: '{_customLanguageCode}' " +
                        $"(shown as \"{_customLanguageDisplayName}\"), {_translationsBySid.Count} translated strings loaded, " +
                        $"{_switchMethods.Count} switch method(s) found, " +
                        $"language-data class {(_bxpType != null ? "found" : "NOT FOUND")}.");

            // Cross-restart persistence: if the user chose our language last
            // time (see the marker-writing in the wrapped dropdown callback
            // below), start a lightweight one-shot check that waits for the
            // game's own language data to become available, then applies
            // our translation and marks it active automatically -- without
            // needing the user to reopen Settings and reselect it.
            if (File.Exists(PersistenceMarkerPath))
            {
                ClassInjector.RegisterTypeInIl2Cpp<BootApplyTicker>();
                var tickerObject = new GameObject("OldenEraCustomLanguageBootTicker");
                UnityEngine.Object.DontDestroyOnLoad(tickerObject);
                tickerObject.AddComponent<BootApplyTicker>();
            }

            // Deliberately no "only once" guard on ApplyTranslationsToGameData:
            // re-running it is cheap (a few thousand dictionary lookups and
            // field sets), and it needs to happen again whenever new content
            // loads -- scenario/campaign-specific text isn't present in the
            // game's data until that specific map is actually loaded, so a
            // single one-time application can never reach it. Hooked to a
            // safe, standard Unity event, not a patch on unknown game code.
            System.Action<Scene, LoadSceneMode> onSceneLoaded = (scene, mode) =>
            {
                if (_customLanguageActive)
                    ApplyTranslationsToGameData();
            };
            SceneManager.sceneLoaded += DelegateSupport.ConvertDelegate<UnityEngine.Events.UnityAction<Scene, LoadSceneMode>>(onSceneLoaded);
        }

        private class LangToken
        {
            public string sid { get; set; } = "";
            public string text { get; set; } = "";
        }

        private class LangFile
        {
            public List<LangToken> tokens { get; set; } = new();
        }

        private static Dictionary<string, string> LoadSidTextMap(string folder)
        {
            var map = new Dictionary<string, string>();
            if (!Directory.Exists(folder))
            {
                Log.LogWarning($"No translated texts found at {folder}.");
                return map;
            }

            foreach (var file in Directory.GetFiles(folder, "*.json", SearchOption.AllDirectories))
            {
                try
                {
                    var json = File.ReadAllText(file);
                    var parsed = JsonSerializer.Deserialize<LangFile>(json,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                    if (parsed?.tokens == null) continue;

                    foreach (var token in parsed.tokens)
                    {
                        if (!string.IsNullOrEmpty(token.sid))
                            map[token.sid] = token.text ?? "";
                    }
                }
                catch (Exception ex)
                {
                    Log.LogWarning($"Failed to parse {file}: {ex.Message}");
                }
            }

            return map;
        }

        // ------------------------------------------------------------------
        // Looks for exactly one folder under lang/ and treats it as the
        // custom language: the folder name is the language's internal
        // identifier (must not collide with the game's own: english,
        // brportugese, czech, french, german, hungarian, italian, japanese,
        // korean, polish, russian, spanish, turkish, ukrainian, zhcn, zhtw),
        // and displayname.txt inside it is what shows up in the dropdown.
        // ------------------------------------------------------------------
        private static bool TryDiscoverCustomLanguage(out string code, out string displayName)
        {
            code = "";
            displayName = "";

            if (!Directory.Exists(LangRootFolder))
                return false;

            var subfolders = Directory.GetDirectories(LangRootFolder);
            if (subfolders.Length == 0)
                return false;

            if (subfolders.Length > 1)
            {
                Log.LogWarning($"Multiple folders found under {LangRootFolder}; only one custom " +
                                "language is supported per install. Using the first one alphabetically.");
            }

            var chosen = subfolders.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).First();
            code = Path.GetFileName(chosen).ToLowerInvariant();

            var displayNamePath = Path.Combine(chosen, "displayname.txt");
            displayName = File.Exists(displayNamePath)
                ? File.ReadAllText(displayNamePath).Trim()
                : code; // fallback: show the raw code if no displayname.txt provided

            if (string.IsNullOrWhiteSpace(displayName))
                displayName = code;

            return true;
        }

        // ------------------------------------------------------------------
        // PATCH 1 — inject the custom language into the Settings dropdown.
        //
        // BhLocalizedDropdown's initializer (Il2CppInterop's own generated
        // name, since the game's original is obfuscated) receives a plain
        // string[] array of language identifiers for the GameObject named
        // "LanguageDropdown" specifically (the same component is reused for
        // ~15 other dropdowns in Settings, hence the name check).
        //
        // BhLocalizedDropdown itself is a real, non-obfuscated class name,
        // so this one stays a compile-time reference.
        //
        // The array is a genuine string[], not a fixed C# enum, so a new
        // entry can just be appended at runtime.
        // ------------------------------------------------------------------
        [HarmonyPatch(typeof(BhLocalizedDropdown), "Method_Public_Void_Action_1_Int32_Array_Int32_Boolean_EDropdownType_0")]
        internal static class Patch_LanguageList
        {
            static void Prefix(BhLocalizedDropdown __instance, ref Il2CppSystem.Action<int> __0, ref Il2CppSystem.Array __1, ref int __2)
            {
                try
                {
                    if (__instance == null || __instance.gameObject == null) return;
                    if (__instance.gameObject.name != "LanguageDropdown") return;
                    if (__1 == null) return;

                    var original = __1.TryCast<Il2CppStringArray>();
                    if (original == null) return;

                    int customIndex = -1;
                    for (int i = 0; i < original.Length; i++)
                    {
                        if (string.Equals(original[i], _customLanguageCode, StringComparison.OrdinalIgnoreCase))
                        {
                            customIndex = i;
                            break;
                        }
                    }

                    if (customIndex < 0)
                    {
                        // Not present yet -- this array is freshly rebuilt
                        // by the game each time Settings initializes, so
                        // inject it again.
                        customIndex = original.Length;
                        var expanded = new Il2CppStringArray(original.Length + 1);
                        for (int i = 0; i < original.Length; i++)
                            expanded[i] = original[i];
                        expanded[original.Length] = _customLanguageCode;
                        __1 = expanded.Cast<Il2CppSystem.Array>();
                    }

                    // The game reconstructs this dropdown (and its notion of
                    // "currently selected index") from its own internal
                    // language state every time Settings initializes, which
                    // doesn't know about our custom entry and always
                    // defaults back to whatever real language it last had
                    // active. If the user's last explicit choice was our
                    // custom language, override the initial selection to
                    // match, so the dropdown shows the right thing instead
                    // of silently reverting.
                    if (_userSelectedCustomLanguage)
                        __2 = customIndex;

                    // The game's own index -> language-string mapping is
                    // built by the caller before this method runs, closing
                    // over its own (unmodified) array -- our swap above
                    // doesn't retroactively change that closure. So
                    // intercept selection directly: forward every other
                    // index unchanged, handle ours by triggering the switch
                    // and applying translations directly ourselves. This is
                    // deliberately never done via patching the switch-method
                    // class to detect the game's own calls to it -- that
                    // approach caused a severe startup hang (one candidate
                    // matching the fingerprint turned out to be an unrelated
                    // method called continuously by the game). Calling
                    // methods directly via reflection never requires
                    // installing a native detour, sidestepping that risk
                    // entirely.
                    var originalCallback = __0;
                    int capturedCustomIndex = customIndex;
                    System.Action<int> wrapped = (selectedIndex) =>
                    {
                        if (selectedIndex == capturedCustomIndex)
                        {
                            _userSelectedCustomLanguage = true;
                            _lastCustomLanguageSelectionTime = DateTime.Now;
                            try { File.WriteAllText(PersistenceMarkerPath, _customLanguageCode); }
                            catch (Exception ex) { Log.LogWarning($"Failed to write persistence marker: {ex.Message}"); }
                            TriggerSwitchToCustomLanguage();
                            _customLanguageActive = true;
                            Log.LogInfo($"Switched to '{_customLanguageCode}'.");
                            ApplyTranslationsToGameData();
                            return;
                        }

                        // Settings' "Confirm" button re-fires this callback
                        // with the game's own saved language index, not a
                        // real user choice -- ignore that within a grace
                        // period after switching to the custom language,
                        // but still forward it to the original callback so
                        // any other game-internal bookkeeping isn't skipped.
                        bool withinGracePeriod = _userSelectedCustomLanguage &&
                                                  (DateTime.Now - _lastCustomLanguageSelectionTime) < ConfirmGracePeriod;
                        if (withinGracePeriod)
                        {
                            originalCallback?.Invoke(selectedIndex);
                            return;
                        }

                        _userSelectedCustomLanguage = false; // a genuine choice of a real language
                        _customLanguageActive = false;
                        try { if (File.Exists(PersistenceMarkerPath)) File.Delete(PersistenceMarkerPath); } catch { }
                        originalCallback?.Invoke(selectedIndex);
                    };
                    __0 = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<int>>(wrapped);
                }
                catch (Exception ex)
                {
                    Log.LogWarning($"Failed to inject custom language into dropdown: {ex.Message}");
                }
            }
        }

        // ------------------------------------------------------------------
        // PATCH 1b — BhLocalizedDropdown.uul(Array):Array converts raw
        // identifiers into localized display text via a dictionary lookup
        // that throws for any identifier without a registered translation.
        // Sidestep it: strip our identifier out before the original method
        // sees it (avoiding the crash), then append our own display name
        // to the result afterward.
        // ------------------------------------------------------------------
        [HarmonyPatch(typeof(BhLocalizedDropdown), "Method_Public_Array_Array_0")]
        internal static class Patch_LocalizeCustomLanguageEntry
        {
            [ThreadStatic] private static bool _stripped;

            static void Prefix(BhLocalizedDropdown __instance, ref Il2CppSystem.Array __0)
            {
                _stripped = false;
                try
                {
                    if (__instance == null || __instance.gameObject == null) return;
                    if (__instance.gameObject.name != "LanguageDropdown") return;
                    if (__0 == null) return;

                    var asStrings = __0.TryCast<Il2CppStringArray>();
                    if (asStrings == null) return;

                    int idx = -1;
                    for (int i = 0; i < asStrings.Length; i++)
                    {
                        if (string.Equals(asStrings[i], _customLanguageCode, StringComparison.OrdinalIgnoreCase))
                        {
                            idx = i;
                            break;
                        }
                    }
                    if (idx < 0) return;

                    var stripped = new Il2CppStringArray(asStrings.Length - 1);
                    int w = 0;
                    for (int i = 0; i < asStrings.Length; i++)
                    {
                        if (i == idx) continue;
                        stripped[w++] = asStrings[i];
                    }

                    __0 = stripped.Cast<Il2CppSystem.Array>();
                    _stripped = true;
                }
                catch (Exception ex)
                {
                    Log.LogWarning($"Failed to strip custom language before localization: {ex.Message}");
                }
            }

            static void Postfix(BhLocalizedDropdown __instance, ref Il2CppSystem.Array __result)
            {
                try
                {
                    if (!_stripped) return;
                    if (__result == null) return;

                    var asStrings = __result.TryCast<Il2CppStringArray>();
                    if (asStrings == null) return;

                    var expanded = new Il2CppStringArray(asStrings.Length + 1);
                    for (int i = 0; i < asStrings.Length; i++)
                        expanded[i] = asStrings[i];
                    expanded[asStrings.Length] = _customLanguageDisplayName;

                    __result = expanded.Cast<Il2CppSystem.Array>();
                }
                catch (Exception ex)
                {
                    Log.LogWarning($"Failed to append custom language display name: {ex.Message}");
                }
            }
        }

        // Calls every discovered switch method directly, once, synchronously
        // -- never patched (see the comment in Patch_LanguageList for why).
        // Calling a method once ourselves can't create the kind of ongoing
        // overhead that caused the earlier hang, even if one candidate
        // turns out to be an unrelated method.
        private static void TriggerSwitchToCustomLanguage()
        {
            foreach (var m in _switchMethods)
            {
                try { m.Invoke(null, new object[] { _customLanguageCode }); }
                catch (Exception ex) { Log.LogWarning($"Switch method {m.Name} threw: {ex.Message}"); }
            }
        }

        // Called by BootApplyTicker once the game's own language data
        // becomes available after a fresh restart, if the persistence
        // marker says the user was last using our custom language.
        internal static void ApplyPersistedLanguageChoice()
        {
            _userSelectedCustomLanguage = true;
            _lastCustomLanguageSelectionTime = DateTime.Now;
            TriggerSwitchToCustomLanguage();
            _customLanguageActive = true;
            Log.LogInfo($"Switched to '{_customLanguageCode}' (restored from previous session).");
            ApplyTranslationsToGameData();
        }

        internal static void LogBootTickerTimeout()
        {
            Log.LogWarning("Boot persistence ticker timed out waiting for game data to become ready.");
        }

        // Cached once: computing this (asm.GetTypes() across the whole
        // assembly) is the most expensive part of any discovery/retry and
        // doesn't change at runtime.
        private static List<Type> _hexTypesCache;

        private static List<Type> GetHexTypes()
        {
            if (_hexTypesCache != null) return _hexTypesCache;

            var hexTypes = new List<Type>();
            foreach (var asmName in new[] { "Hex", "Hex.Shared" })
            {
                var asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == asmName);
                if (asm == null) continue;
                try { hexTypes.AddRange(asm.GetTypes()); }
                catch (ReflectionTypeLoadException ex) { hexTypes.AddRange(ex.Types.Where(t => t != null)); }
                catch { }
            }
            _hexTypesCache = hexTypes;
            return hexTypes;
        }

        private static void DiscoverGameTypes()
        {
            var hexTypes = GetHexTypes();
            DiscoverSwitchMethods(hexTypes);
            DiscoverBxp(hexTypes);
        }

        // The class holding the language-switch method(s). Identified by
        // having several sibling (string):void methods plus several
        // (string,string):void and (string,out string):bool methods -- a
        // combination distinctive enough that no unrelated class is likely
        // to coincidentally match it. Score-based, not a strict threshold,
        // so minor shifts in exact counts after a game update don't break
        // discovery.
        private static void DiscoverSwitchMethods(List<Type> hexTypes)
        {
            Type bestType = null;
            int bestScore = 0;

            foreach (var type in hexTypes)
            {
                if (type.IsEnum || type.IsInterface) continue;
                try
                {
                    var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                                                   BindingFlags.Static | BindingFlags.DeclaredOnly)
                        .Where(m => !m.IsSpecialName) // excludes compiler-generated property get_/set_ methods
                        .ToArray();

                    int stringVoid = methods.Count(m =>
                        m.ReturnType == typeof(void) && m.GetParameters().Length == 1 &&
                        m.GetParameters()[0].ParameterType == typeof(string));
                    int stringStringVoid = methods.Count(m =>
                        m.ReturnType == typeof(void) && m.GetParameters().Length == 2 &&
                        m.GetParameters()[0].ParameterType == typeof(string) &&
                        m.GetParameters()[1].ParameterType == typeof(string));
                    int stringOutStringBool = methods.Count(m =>
                    {
                        var ps = m.GetParameters();
                        return m.ReturnType == typeof(bool) && ps.Length == 2 &&
                               ps[0].ParameterType == typeof(string) &&
                               ps[1].ParameterType.IsByRef && ps[1].ParameterType.GetElementType() == typeof(string);
                    });

                    if (stringVoid < 2) continue; // need multiple sibling switch-like methods, not just one

                    int score = stringVoid * 10 + stringStringVoid * 5 + stringOutStringBool * 5;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestType = type;
                    }
                }
                catch { }
            }

            _switchMethods.Clear();
            if (bestType == null)
            {
                Log.LogWarning("Could not find the language-switch method class (fingerprint match failed). " +
                                "Custom language selection will not work -- see README's Known limitations.");
                return;
            }

            var allCandidates = bestType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                                                     BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName && m.ReturnType == typeof(void) && m.GetParameters().Length == 1 &&
                            m.GetParameters()[0].ParameterType == typeof(string))
                .ToList();

            // Exclude "_PDM_" variants: an Il2CppInterop naming artifact
            // for methods sharing an identical IL body with another method
            // (a form of deduplication). These aren't part of the original,
            // confirmed-safe set of sibling switch methods.
            _switchMethods = allCandidates.Where(m => !m.Name.Contains("_PDM_")).ToList();
        }

        // The live language-data holder. Identified by having a
        // property/field of type ELang (very distinctive) plus at least
        // two Dictionary<string,*> members. Once the type is found, a
        // static member holding a live instance of it is searched for
        // lazily, on first actual use (see EnsureBxpInstanceAndMembers) --
        // not here, since Load() runs early enough that the game may not
        // have constructed an instance yet.
        private static void DiscoverBxp(List<Type> hexTypes)
        {
            Type bxpType = null;
            int bestScore = 0;

            foreach (var type in hexTypes)
            {
                if (type.IsEnum || type.IsInterface) continue;
                try
                {
                    var memberTypes = type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                        .Select(p => p.PropertyType)
                        .Concat(type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                            .Select(f => f.FieldType))
                        .ToList();

                    bool hasElang = memberTypes.Any(t => t == typeof(ELang));
                    int dictCount = memberTypes.Count(t =>
                        t.IsGenericType && t.Name.StartsWith("Dictionary") &&
                        t.GetGenericArguments().Length == 2 && t.GetGenericArguments()[0] == typeof(string));

                    if (!hasElang || dictCount < 2) continue;

                    int score = 50 + dictCount * 10;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bxpType = type;
                    }
                }
                catch { }
            }

            if (bxpType == null)
            {
                Log.LogWarning("Could not find the language-data class (fingerprint match failed). " +
                                "Translation will not work -- see README's Known limitations.");
                return;
            }

            _bxpType = bxpType;
        }

        // Lazily resolves the live bxp instance and its dictionary/text
        // properties, retried each call until successful (cheap once
        // cached). Must stay lazy rather than run once at startup, since
        // the instance may not exist yet that early.
        private static bool EnsureBxpInstanceAndMembers()
        {
            if (_bxpInstance != null && _bxqTargets.Count > 0) return true;
            if (_bxpType == null) return false;

            if (_bxpInstance == null)
            {
                var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                foreach (var type in GetHexTypes())
                {
                    try
                    {
                        var prop = type.GetProperties(flags).FirstOrDefault(p => p.PropertyType == _bxpType);
                        if (prop != null)
                        {
                            var val = prop.GetValue(null);
                            if (val != null) { _bxpInstance = val; break; }
                        }

                        var field = type.GetFields(flags).FirstOrDefault(f => f.FieldType == _bxpType);
                        if (field != null)
                        {
                            var val = field.GetValue(null);
                            if (val != null) { _bxpInstance = val; break; }
                        }
                    }
                    catch { }
                }

                if (_bxpInstance == null) return false; // not ready yet -- try again next call
            }

            if (_bxqTargets.Count == 0)
                DiscoverBxDictAndTextProperty(_bxpType, _bxpInstance);

            return _bxqTargets.Count > 0;
        }

        // Finds bxp's Dictionary<string,*>-shaped member(s) whose value
        // type looks like the translatable-text entry (exactly two string
        // properties -- distinguishing it from the other, unrelated
        // Dictionary<string,TokenArgs> member, which has only one), then
        // determines which of the two string properties is the display
        // text by checking, on a real dictionary entry, which one does
        // NOT match the dictionary key -- that one is the text; the other
        // is the sid stored redundantly inside the value. Every matching
        // candidate is added as a mutation target (not just the first),
        // since more than one accessor with this shape can point to
        // genuinely different underlying dictionary instances.
        private static void DiscoverBxDictAndTextProperty(Type bxpType, object bxpInstance)
        {
            var instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            var candidates = new List<(PropertyInfo prop, Type valueType)>();
            foreach (var p in bxpType.GetProperties(instFlags))
            {
                if (p.PropertyType.IsGenericType && p.PropertyType.GetGenericArguments().Length == 2 &&
                    p.PropertyType.GetGenericArguments()[0] == typeof(string))
                {
                    candidates.Add((p, p.PropertyType.GetGenericArguments()[1]));
                }
            }

            foreach (var (prop, valueType) in candidates)
            {
                try
                {
                    var stringProps = valueType.GetProperties(instFlags).Where(p => p.PropertyType == typeof(string)).ToList();
                    if (stringProps.Count != 2) continue;

                    var dictObj = prop.GetValue(bxpInstance);
                    if (dictObj == null) continue;

                    var tryGetValue = dictObj.GetType().GetMethod("TryGetValue");
                    foreach (var sid in _translationsBySid.Keys)
                    {
                        object[] args = { sid, null };
                        bool found;
                        try { found = (bool)tryGetValue.Invoke(dictObj, args); }
                        catch { continue; }
                        if (!found) continue;

                        var value = args[1];
                        var p0Val = stringProps[0].GetValue(value) as string;
                        var textProp = string.Equals(p0Val, sid, StringComparison.Ordinal) ? stringProps[1] : stringProps[0];
                        _bxqTargets.Add((prop, textProp));
                        break;
                    }
                }
                catch { }
            }

            if (_bxqTargets.Count == 0)
            {
                Log.LogWarning("Could not identify the translatable-text dictionary on the language-data class " +
                                "(fingerprint match failed, or none of your sids exist in game data yet). " +
                                "Translation may not work -- see README's Known limitations.");
            }
        }

        internal static bool IsGameDataReady() => EnsureBxpInstanceAndMembers();

        // ------------------------------------------------------------------
        // Directly edits the game's own already-loaded localization data:
        // your translated strings get written into the same structure the
        // game's own lookup logic already reads from, keyed by sid. From
        // then on that lookup returns your translation on its own,
        // including correctly substituting values into templated text
        // downstream, the same way it already does for the 16 official
        // languages.
        //
        // Deliberately no "only once" guard: re-running this is cheap and
        // it needs to happen again whenever new content loads (see the
        // sceneLoaded hook in Load()).
        // ------------------------------------------------------------------
        private static void ApplyTranslationsToGameData()
        {
            if (!EnsureBxpInstanceAndMembers())
            {
                LogApply("Skipped: game data not ready yet. Will retry automatically on the next language switch or scene load.");
                return;
            }

            try
            {
                var missingSids = new List<string>();
                bool loggedMissing = false;
                bool capturedEnglishText = _translationsByEnglishText.Count > 0; // only need to do this once, ever

                int totalApplied = 0, totalMissing = 0, totalErrors = 0;

                foreach (var (dictProp, textProp) in _bxqTargets)
                {
                    var dictObj = dictProp.GetValue(_bxpInstance);
                    if (dictObj == null) continue;

                    var tryGetValue = dictObj.GetType().GetMethod("TryGetValue");

                    int applied = 0, missing = 0, errors = 0;
                    missingSids.Clear();
                    foreach (var (sid, translatedText) in _translationsBySid)
                    {
                        try
                        {
                            object[] args = { sid, null };
                            bool found = (bool)tryGetValue.Invoke(dictObj, args);
                            if (!found) { missing++; missingSids.Add(sid); continue; }

                            // Capture the original text before overwriting
                            // it, building a live, always-accurate English
                            // -> translation map from the exact data being
                            // mutated. Only needs doing once, from the
                            // first target, since every target starts with
                            // the same underlying English content.
                            if (!capturedEnglishText)
                            {
                                var originalText = textProp.GetValue(args[1]) as string;
                                if (!string.IsNullOrEmpty(originalText))
                                    _translationsByEnglishText[originalText] = translatedText;
                            }

                            textProp.SetValue(args[1], translatedText);
                            applied++;
                        }
                        catch { errors++; }
                    }

                    capturedEnglishText = true;
                    totalApplied += applied;
                    totalMissing += missing;
                    totalErrors += errors;

                    if (!loggedMissing)
                    {
                        var missingLogPath = Path.Combine(PluginFolder, "missing_sids_log.txt");
                        try { File.WriteAllText(missingLogPath, string.Join("\n", missingSids)); } catch { }
                        loggedMissing = true;
                    }
                }

                LogApply($"Applied {totalApplied} translation(s) across {_bxqTargets.Count} target(s), " +
                         $"{totalMissing} not found in game data, {totalErrors} error(s).");

                SweepVisibleTextElements();
            }
            catch (Exception ex)
            {
                LogApply($"EXCEPTION: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // Simple, append-only log for translation application results and
        // missing-sid tracking -- separate from BepInEx's own log so it's
        // easy to check specifically after selecting your language. See
        // README's Troubleshooting section.
        private static void LogApply(string s)
        {
            try
            {
                File.AppendAllText(Path.Combine(PluginFolder, "apply_translations_log.txt"),
                    $"{DateTime.Now:HH:mm:ss}  {s}" + Environment.NewLine);
            }
            catch { }
        }

        // One-time sweep of already-visible text elements: the game's UI
        // queries display text once (likely at construction) and doesn't
        // re-query the underlying data after this mod mutates it, so
        // anything already on screen when a language switch happens stays
        // stale until it does. Finds and directly swaps any text matching
        // a known original English string -- not an ongoing interception
        // patch, just a single pass over what's currently visible.
        private static void SweepVisibleTextElements()
        {
            if (_translationsByEnglishText.Count == 0) return;

            try
            {
                var tmpTexts = UnityEngine.Object.FindObjectsOfType<TMPro.TMP_Text>();
                foreach (var t in tmpTexts)
                {
                    if (t == null) continue;
                    if (_translationsByEnglishText.TryGetValue(t.text, out var translated))
                        t.text = translated;
                }

                var legacyTexts = UnityEngine.Object.FindObjectsOfType<UnityEngine.UI.Text>();
                foreach (var t in legacyTexts)
                {
                    if (t == null) continue;
                    if (_translationsByEnglishText.TryGetValue(t.text, out var translated))
                        t.text = translated;
                }
            }
            catch { }
        }
    }

    // ==========================================================================
    // One-shot check (not an ongoing periodic operation): polls once per
    // frame for the game's own language data to become available after a
    // fresh restart, then applies the persisted language choice and stops
    // ticking. Bounded by a timeout so it can't run indefinitely if
    // something goes wrong.
    // ==========================================================================
    public class BootApplyTicker : MonoBehaviour
    {
        public BootApplyTicker(IntPtr ptr) : base(ptr) { }

        private int _framesWaited = 0;
        private const int MaxFramesToWait = 1800; // roughly 30 seconds at 60fps

        // Checking readiness does a reflection scan across every type in
        // Hex/Hex.Shared when the instance isn't cached yet -- throttled
        // to a few times a second rather than every frame, since that's
        // negligible cost while staying responsive.
        private const int CheckIntervalFrames = 30;

        private void Update()
        {
            _framesWaited++;
            if (_framesWaited % CheckIntervalFrames != 0 && _framesWaited <= MaxFramesToWait) return;

            if (Plugin.IsGameDataReady())
            {
                Plugin.ApplyPersistedLanguageChoice();
                Destroy(gameObject);
                return;
            }

            if (_framesWaited > MaxFramesToWait)
            {
                Plugin.LogBootTickerTimeout();
                Destroy(gameObject);
            }
        }
    }
}
