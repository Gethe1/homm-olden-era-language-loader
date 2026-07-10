# Olden Era Custom Language

Adds a custom language as a real, selectable entry in Heroes of Might and
Magic: Olden Era's Settings → Language dropdown, translated using your own
translation files. Built with BepInEx 6 (IL2CPP).

## Known limitations

- **Selecting your language requires a game restart to fully take hold.**
  Picking it in Settings switches the game into that language state
  correctly, and it persists across restarts from then on — but not
  everything already on screen updates immediately. After selecting your
  language once, restart the game; from then on it starts directly in your
  language, fully translated, with no further action needed.
- **Map/scenario names can't be translated.** These come from a separate
  data source (`quickstart.json`-driven scenario metadata) outside the
  shared localization system this mod hooks into.

## Requirements

- The game with **BepInEx 6 (IL2CPP)** installed and launched at least once
  (so `BepInEx/interop/` and `BepInEx/core/` exist). 
  [In nexusmods for HOMM Olden Era specifically](https://www.nexusmods.com/heroesofmightandmagicoldenera/mods/36)
- [.NET 6 SDK](https://dotnet.microsoft.com/download) or newer, to build the
  plugin.
- Your translation, in the same file format the game itself uses (below).

## Quick start

1. Inside `OldenEraCustomLanguage/lang/`, create one folder named after your
   language — lowercase, no spaces, e.g. `finnish`:

   ```
   lang/
     finnish/
       displayname.txt   <- one line: what shows in the dropdown, e.g. "Suomi"
       texts/
         menu.json        <- your translated files, same names/format
         ui.json              as the game's own Lang/<language>/texts/*.json
         dialogues.json
         ...               (see File format below for the full list)
   ```

2. Build and deploy:
   ```bash
   ./build.sh "/path/to/Heroes of Might and Magic Olden Era"
   ```
   This builds the plugin and copies it, along with your `lang/` folder,
   into `BepInEx/plugins/OldenEraCustomLanguage/`.

3. Launch the game, open Settings → General → Language, select your
   language (shown as whatever's in `displayname.txt`), then **restart the
   game** — see Known limitations above. From then on it starts directly in
   your language.

Re-running `build.sh` never touches your `lang/` folder once it's deployed,
so rebuilding after a game patch is always safe.

## Updating your translation later

Edit the files under
`BepInEx/plugins/OldenEraCustomLanguage/lang/<your-language>/texts/`
directly — no rebuild needed, changes apply next launch.

## File format

The game's own reference files, if you want to check the source text for a
`sid` or extract more categories, live inside the game install at
`HeroesOldenEra_Data/StreamingAssets/Core.zip` → `Lang/english/texts/*.json`.

Each file looks like this:

```json
{
  "tokens": [
    { "sid": "navigationPanel_matchmaking", "text": "Find Opponent" },
    { "sid": "navigationPanel_matchmaking_time", "text": "Look for Match" }
  ]
}
```

Your file uses the same `sid` values, with `text` replaced by your
translation:

```json
{
  "tokens": [
    { "sid": "navigationPanel_matchmaking", "text": "Etsi vastustaja" },
    { "sid": "navigationPanel_matchmaking_time", "text": "Etsi peliä" }
  ]
}
```

The `sid` is the join key this mod uses to find and replace the right
string in the game's own data — it's never shown to the player. You don't
need every file or every `sid` translated; anything you skip just stays in
English.

Category files the game uses: `artifacts`, `campaign`, `cinematic`,
`cities`, `customMaps`, `dialogues`, `factionLaws`, `heroInfo`,
`heroSkills`, `magic`, `magic_buff`, `mapObjects`, `menu`, `tutorial`, `ui`,
`unitsAbility`, `unitsBuff`. (`unsorted.json` also exists in English but
isn't present in every official language and can usually be skipped.)

## Troubleshooting

- **Language doesn't appear in the dropdown** — check `BepInEx/LogOutput.log`
  for a line starting with `[Olden Era Custom Language]`. "No custom
  language found" means your `lang/<name>/` folder isn't where the plugin
  expects it, or is empty.
- **Language appears but text doesn't change** — check the same log line
  for "translated strings loaded." If it's 0, your `texts/*.json` files
  likely don't parse (check for JSON syntax errors). If it's a real number
  but text still shows English, restart the game after selecting your
  language.
- **Build fails** — see the comments in `build.sh`. Most failures are either
  a missing .NET SDK, or BepInEx not having been launched once yet (needed
  to generate `BepInEx/interop/`).

## How this works

Three Harmony patches, found via runtime tracing and a Cpp2IL decompilation
dump:

1. **Dropdown injection** — the language list is a plain `string[]`, not a
   fixed enum, so a new entry can be appended at runtime.
2. **Crash avoidance** — the game's localization step throws for any
   identifier without a registered display name, so the custom identifier
   is stripped out before that step and the display name appended after.
3. **Translation** — rather than intercept UI text as it's displayed
   (tried first; only ever achieved partial, inconsistent coverage), this
   directly edits the game's own already-loaded localization data: your
   translated strings get written into the same structure the game's own
   lookup logic reads from, keyed by `sid`. From then on that lookup
   returns your translation on its own — including correctly substituting
   values into templated text, the same way it already does for the game's
   16 official languages.

None of this modifies any game file — everything lives in this plugin's own
folder. It should survive most future game patches, as long as the hooked
methods' shapes don't change.
