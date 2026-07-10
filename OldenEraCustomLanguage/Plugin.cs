using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Hex.UI;
using Hex.UI.GeneralKit;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace OldenEraCustomLanguage
{
    // ======================================================================
    // Olden Era – Custom Language
    //
    // Adds one custom language as a real, selectable entry in the in-game
    // Settings > Language dropdown.
    //
    // Display-layer text translation (intercepting .text/SetText/etc.) has
    // been removed -- it only ever achieved partial, inconsistent coverage
    // no matter how many display APIs were found and patched. File-load
    // redirection was also investigated and abandoned -- all language data
    // loads before any BepInEx plugin can hook anything, so there's no
    // point to intercept.
    //
    // Current approach: directly edit the game's own already-loaded
    // in-memory data. bxp (confirmed class: ObjectPublicStELDi2ObStbwToDi2Unique)
    // holds a Dictionary<string, bxq> keyed by sid, where bxq (confirmed
    // class: ObjectPublicStbwStbwStbwUnique) has a "bwoo"-equivalent
    // property (field_Public_String_1) holding the actual display text.
    // Setting that property directly means the game's own unmodified
    // hnu/pii lookup logic returns our translation from then on --
    // including correctly substituting values into templated text, since
    // that happens downstream of this data, the same way it already does
    // for the 16 official languages.
    //
    // Fully data-driven: drop your files under lang/<your-language>/ next
    // to this DLL (see README.md) -- nothing here needs to be edited or
    // rebuilt for a different language.
    // ======================================================================
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class Plugin : BasePlugin
    {
        public const string PluginGuid = "yourname.oldenera.customlanguage";
        public const string PluginName = "Olden Era Custom Language";
        public const string PluginVersion = "1.0.0";

        internal static ManualLogSource Log;

        private static readonly string PluginFolder =
            Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? ".";
        private static readonly string LangRootFolder = Path.Combine(PluginFolder, "lang");

        // Discovered at startup from the lang/ folder -- see
        // TryDiscoverCustomLanguage below. Empty until Load() runs.
        private static string _customLanguageCode = "";
        private static string _customLanguageDisplayName = "";
        private static bool _customLanguageActive = false;

        // True once the user has explicitly picked the custom language via
        // its dropdown entry, false once they explicitly pick a real
        // language instead. Separate from _customLanguageActive because the
        // game's own Settings re-initialization defensively re-applies
        // whatever it considers the "real" current language every time the
        // menu reloads, which looks identical to the user manually
        // switching back -- this flag lets us tell the difference and
        // re-assert the custom language instead of accepting the reversion.
        private static bool _userSelectedCustomLanguage = false;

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

            var harmony = new Harmony(PluginGuid);
            harmony.PatchAll(typeof(Plugin).Assembly);

            _translationsBySid = LoadSidTextMap(Path.Combine(LangRootFolder, _customLanguageCode, "texts"));

            Log.LogInfo($"{PluginName} loaded. Custom language: '{_customLanguageCode}' " +
                        $"(shown as \"{_customLanguageDisplayName}\"), {_translationsBySid.Count} translated strings loaded.");

            // Cross-restart persistence: if the user chose our language last
            // time (see the marker-writing in the wrapped dropdown callback
            // below), start a lightweight one-shot check that waits for the
            // game's own language data to become available, then applies
            // our translation and marks it active automatically -- without
            // needing the user to reopen Settings and reselect it.
            if (File.Exists(PersistenceMarkerPath))
            {
                Log.LogInfo("Persistence marker found -- will auto-apply once game data is ready.");
                ClassInjector.RegisterTypeInIl2Cpp<BootApplyTicker>();
                var tickerObject = new GameObject("OldenEraCustomLanguageBootTicker");
                UnityEngine.Object.DontDestroyOnLoad(tickerObject);
                tickerObject.AddComponent<BootApplyTicker>();
            }

            System.Action<Scene, LoadSceneMode> onSceneLoaded = (scene, mode) =>
            {
                if (_customLanguageActive)
                    ApplyTranslationsToGameData();
            };
            SceneManager.sceneLoaded += DelegateSupport.ConvertDelegate<UnityEngine.Events.UnityAction<Scene, LoadSceneMode>>(onSceneLoaded);
        }

        private static readonly string PersistenceMarkerPath = Path.Combine(PluginFolder, "selected_language.marker");

        private static Dictionary<string, string> _translationsBySid = new();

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
        // The array is a genuine string[], not a fixed C# enum, so we can
        // just append at runtime -- no enum-extension hacks needed. This is
        // also inherently robust to the list changing size/order in future
        // patches: nothing here hardcodes a count or index.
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
                    // language state every time Settings initializes --
                    // which doesn't know about our custom entry, so it
                    // always defaults back to whatever real language it
                    // last had active (e.g. English). If the user's last
                    // explicit choice was our custom language, override the
                    // initial selection to match, so the dropdown shows the
                    // right thing instead of silently reverting.
                    if (_userSelectedCustomLanguage)
                        __2 = customIndex;

                    // The game's own index -> language-string mapping is
                    // built by the caller before this method runs, closing
                    // over its own (unmodified) array -- our swap above
                    // doesn't retroactively change that closure. So
                    // intercept selection directly: forward every other
                    // index unchanged, handle ours by calling the switch
                    // method ourselves (which also fires Patch_OnLanguageChanged
                    // below automatically, since Harmony patches apply
                    // regardless of call site).
                    var originalCallback = __0;
                    int capturedCustomIndex = customIndex;
                    System.Action<int> wrapped = (selectedIndex) =>
                    {
                        if (selectedIndex == capturedCustomIndex)
                        {
                            _userSelectedCustomLanguage = true;
                            try { File.WriteAllText(PersistenceMarkerPath, _customLanguageCode); } catch { }
                            ObjectPublicAbstractSealedDi2StFobpTMDi2StbpUnique.Method_Public_Static_Void_String_0(_customLanguageCode);
                            return;
                        }
                        _userSelectedCustomLanguage = false; // user explicitly picked a real language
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

        // ------------------------------------------------------------------
        // PATCH 2 — fires once per language switch (confirmed via recon),
        // called with the game's own lowercase identifier. Tracks whether
        // our custom language is currently active.
        // ------------------------------------------------------------------
        [HarmonyPatch(typeof(ObjectPublicAbstractSealedDi2StFobpTMDi2StbpUnique), "Method_Public_Static_Void_String_0")]
        internal static class Patch_OnLanguageChanged
        {
            static void Postfix(string __0)
            {
                bool isOurLanguage = string.Equals(__0, _customLanguageCode, StringComparison.OrdinalIgnoreCase);

                if (_userSelectedCustomLanguage && !isOurLanguage)
                {
                    // The game's own re-application of its "real" saved
                    // language likely just fired again (e.g. as part of
                    // loading a new game/map) -- not an actual user choice,
                    // since that only happens through our wrapped dropdown
                    // callback. Ignore it and stay in our custom language.
                    Log.LogInfo($"Ignoring reversion to '{__0}' -- staying in '{_customLanguageCode}'.");
                    _customLanguageActive = true;
                    return;
                }

                _customLanguageActive = isOurLanguage;
                if (_customLanguageActive)
                {
                    Log.LogInfo($"Switched to '{_customLanguageCode}'.");
                    ApplyTranslationsToGameData();
                }
            }
        }

        // ------------------------------------------------------------------
        // Confirmed via inspection: bxp's "bwoj" dictionary (Dictionary
        // <string, bxq>, BepInEx names: field_Private_Dictionary_2_String_
        // ObjectPublicStbwStbwStbwUnique_0 / ObjectPublicStbwStbwStbwUnique)
        // holds a bxq per sid, whose field_Public_String_0 is the sid
        // itself and field_Public_String_1 (bwoo) is the actual display
        // text. Setting that property directly edits the same data the
        // game's own hnu/pii lookup already reads from -- so its own
        // unmodified logic returns our translation afterward, including
        // correctly substituting values into templated text downstream,
        // the same way it already does for the 16 official languages.
        // ------------------------------------------------------------------
        // Deliberately no "only once" guard: re-running this is cheap (a
        // few thousand dictionary lookups and field sets, not an expensive
        // scan), and it needs to happen again whenever new content loads --
        // scenario/campaign-specific text (e.g. "prisoners_*" sids) isn't
        // present in the game's data until that specific map is actually
        // loaded, so a single one-time application can never reach it.
        // Hooked to SceneManager.sceneLoaded (a safe, standard Unity event,
        // not a patch on unknown game code) so this re-applies whenever a
        // new scene loads, catching lazily-loaded content automatically.

        internal static ObjectPublicStELDi2ObStbwToDi2Unique TryGetBxpInstance()
        {
            var ipType = typeof(ObjectPublicAbstractSealedObbpObbpObbpUnique);
            var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;

            var bxpProp = ipType.GetProperties(flags).FirstOrDefault(p => p.PropertyType == typeof(ObjectPublicStELDi2ObStbwToDi2Unique));
            if (bxpProp != null)
            {
                var val = bxpProp.GetValue(null) as ObjectPublicStELDi2ObStbwToDi2Unique;
                if (val != null) return val;
            }

            var bxpField = ipType.GetFields(flags).FirstOrDefault(f => f.FieldType == typeof(ObjectPublicStELDi2ObStbwToDi2Unique));
            if (bxpField != null)
                return bxpField.GetValue(null) as ObjectPublicStELDi2ObStbwToDi2Unique;

            return null;
        }

        private static void ApplyTranslationsToGameData()
        {
            var logPath = Path.Combine(PluginFolder, "apply_translations_log.txt");
            void Log_(string s)
            {
                try { File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss.fff}  {s}" + Environment.NewLine); }
                catch { }
            }

            try
            {
                Log_($"Applying {_translationsBySid.Count} translations to live game data...");

                var instFlags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;

                object bxpInstance = TryGetBxpInstance();

                if (bxpInstance == null)
                {
                    Log_("FAILED: could not find bxp instance.");
                    return;
                }

                var bxpType = typeof(ObjectPublicStELDi2ObStbwToDi2Unique);

                object dictObj = null;
                foreach (var p in bxpType.GetProperties(instFlags))
                {
                    if (p.PropertyType.IsGenericType && p.PropertyType.GetGenericArguments().Length == 2 &&
                        p.PropertyType.GetGenericArguments()[0] == typeof(string) &&
                        p.PropertyType.GetGenericArguments()[1] == typeof(ObjectPublicStbwStbwStbwUnique))
                    {
                        dictObj = p.GetValue(bxpInstance);
                        break;
                    }
                }
                if (dictObj == null)
                {
                    foreach (var f in bxpType.GetFields(instFlags))
                    {
                        if (f.FieldType.IsGenericType && f.FieldType.GetGenericArguments().Length == 2 &&
                            f.FieldType.GetGenericArguments()[0] == typeof(string) &&
                            f.FieldType.GetGenericArguments()[1] == typeof(ObjectPublicStbwStbwStbwUnique))
                        {
                            dictObj = f.GetValue(bxpInstance);
                            break;
                        }
                    }
                }

                if (dictObj == null)
                {
                    Log_("FAILED: could not find the bxq dictionary.");
                    return;
                }

                var tryGetValue = dictObj.GetType().GetMethod("TryGetValue");
                var bxqType = typeof(ObjectPublicStbwStbwStbwUnique);
                var textProp = bxqType.GetProperty("field_Public_String_1", instFlags);
                if (textProp == null)
                {
                    Log_("FAILED: could not find the text property (field_Public_String_1) on bxq.");
                    return;
                }

                int applied = 0, missing = 0, errors = 0;
                var missingSids = new List<string>();
                foreach (var (sid, translatedText) in _translationsBySid)
                {
                    try
                    {
                        object[] args = { sid, null };
                        bool found = (bool)tryGetValue.Invoke(dictObj, args);
                        if (!found) { missing++; missingSids.Add(sid); continue; }

                        textProp.SetValue(args[1], translatedText);
                        applied++;
                    }
                    catch (Exception ex)
                    {
                        errors++;
                        if (errors <= 5)
                            Log_($"  '{sid}': error setting value: {ex.Message}");
                    }
                }

                Log_($"Done. Applied: {applied}, not found in game data: {missing}, errors: {errors}.");

                var missingLogPath = Path.Combine(PluginFolder, "missing_sids_log.txt");
                try { File.WriteAllText(missingLogPath, string.Join("\n", missingSids)); }
                catch (Exception ex) { Log_($"Could not write missing sids log: {ex.Message}"); }
            }
            catch (Exception ex)
            {
                Log_($"EXCEPTION: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            }
        }

        // Called by BootApplyTicker (see bottom of this file) once the
        // game's own language data becomes available after a fresh
        // restart, if the persistence marker says the user was last using
        // our custom language.
        internal static void ApplyPersistedLanguageChoice()
        {
            _userSelectedCustomLanguage = true;
            ObjectPublicAbstractSealedDi2StFobpTMDi2StbpUnique.Method_Public_Static_Void_String_0(_customLanguageCode);
        }

        internal static void LogBootTickerTimeout()
        {
            Log.LogWarning("Boot persistence ticker timed out waiting for game data to become ready.");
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

        private void Update()
        {
            _framesWaited++;

            if (Plugin.TryGetBxpInstance() != null)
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
