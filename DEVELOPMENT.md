# Custom Jukebox (SPT 5.0)

Turns any audio file you drop in a folder into a buyable tape for the vanilla
**Audio recorder**. Buy tapes from Ragman, put the recorder in your special
slot, and the built-in recorder UI plays your music in raid.

No custom items in the trader UI besides the tapes, no new recorder, no custom
prefab. It reuses the recorder and tape system that already ship with Tarkov
1.3.

---

## How it works

Two halves that share one deterministic id scheme:

**Server** (`CustomJukebox.Server.dll`, `user/mods/CustomJukebox/`)

1. Scans `BepInEx/plugins/CustomJukebox/tracks/`.
2. Reads the file's tags (ID3v2/ID3v1, FLAC Vorbis comments, M4A `ilst`,
   WAV `LIST/INFO`) for **title**, **artist** and **album**. The tape is named
   `Artist - Title`; without tags the file name is cleaned up
   (`kino-gruppa-krovi` becomes `Kino Gruppa Krovi`).
3. For every `.mp3` / `.wav` / `.flac` / `.m4a` / `.wma`, clones one of five
   vanilla audio tape templates through `CustomItemService.CreateItemFromClone`,
   parents it under the root `Item` node (`54009119af1c881c07000029`), and sets
   its `TapeID` to `jbx_<24 hex of md5(file name)>`. The five clone sources are
   `day35` (`68889aca77aeb067290816f1`), `witness` (`688897e094cca0a80b070aed`),
   `moreman_01` (`688896b3ea36baf84d085544`), `igor_01` (`6811e9119b009e592c07a59e`)
   and `scientist` (`69bb4673d6c67f6265004aca`). The pick is a hash of the track
   id, so it looks random across tracks but the same tape keeps the same shell on
   every start. The "For the BEARs" tape (`68889a2f94cca0a80b070af1`) is not used.
4. Sets the new template's item type to `Item` and logs
   `type <id>: Item -> Item questItem=False parent=...`. The game builds every
   item under the vanilla `Tapes` node as a quest tape, and a quest tape goes to
   the task item stash instead of a normal container. A plain item has no such
   rule, so the tape behaves like any other stash item and still keeps the tape
   name, icon, description and sound keys.
5. Clears `QuestConditions` / `CompletableConditions` and sets
   `Personal = false`, `QuestItem = false`. SPT still sends every item of the tape
   base class to the quest stash; a Harmony patch exempts exactly the mod's
   templates, so tapes stay in the normal stash and can be carried into a raid.
   Profiles that already contain mod tapes in the quest stash are cleaned up when
   the server loads them, and every tape is given a free stash cell so it stays
   movable.
6. Adds the tape to the fixed lists that the pocket special slots and the secure
   container grids accept. Those lists do not contain tapes, so without this step
   the game answers "Item is incompatible". Log line:
   `slot lists for <id>: 23 filter(s) now take the tape`.
7. Adds the `<tplId> Name` / `ShortName` / `Description` locale keys plus
   `TapesSubs/jbx_...` and `TapesText/jbx_...`, and appends an entry to the
   `Tapes` subtitle table, so the vanilla recorder panel has a name,
   description and text track for the tape.
8. Adds the item to the handbook's tape category (`65bcab6877b93a04772ae2d8`).
   The recorder's "Play tape" window lists tapes out of that category, so a tape
   missing there is invisible even when you own it.
9. Appends one offer per tape to Ragman's assort: 15000 RUB, loyalty 1,
   unlimited stock.

**Client** (`CustomJukebox.Client.dll`, `BepInEx/plugins/CustomJukebox/`)

1. Indexes the folder at game start - file name to `jbx_...` id - and reads
   each file's tags for the tape's shown name. Nothing is decoded yet.
2. Decodes a tape **when it is about to be played**: inserting it into the
   recorder, opening the recorder panel, or pressing play. WAV is parsed in
   managed code; everything else goes through the Windows Media Foundation
   source reader (16-bit PCM out) and is uploaded with `AudioClip.Create` +
   `SetData`. `UnityWebRequestMultimedia` is deliberately not used: its ICall
   (`DownloadHandlerAudioClip::Create_Injected`) is not registered in this
   IL2CPP build and throws on every call. The file is handed to the source
   reader as a plain path, never as an escaped `file:///` URL: on a name that is
   not ASCII the escaped form fails with `0x80070002` ("file not found") for a
   file that is there, which is silence and no other symptom. If a name still
   cannot be opened, the track is copied under a hex name to
   `%TEMP%\customjukebox` and opened from there; the log names the route that
   worked.
3. Pins each clip with `HideFlags.DontUnloadUnusedAsset`. Without that, the
   asset sweep that runs when a raid loads destroys the clip, the recorder sees
   a zero-length tape, and playback silently fails.
4. Harmony-prefixes `AudioTapesCollection.GetAudioClip(string)` and returns the
   cached clip when the id starts with `jbx_`.
5. A mod tape is a plain `Item` on the client too (log line
   `tape item jbx_...: class=Item quest=False`), so no tape rule applies to it.
6. The recorder only accepts tape items, so when it asks for its tape list
   (`PlayerRecorderController.FindTapes`) the mod adds one **stand-in tape** per
   tape you own: a detached `TapeItem` built from the real template and the track
   id, not part of any inventory. The vanilla window, buttons, subtitles and the
   raid insert/play animations then run unchanged, while the item in your stash
   stays an ordinary item. Log line: `shadow tape ok ...`.
7. The stand-in copies the template id and the parent id of the real template.
   The game looks up the subtitle data and the sound by those ids. Without them
   the recorder logs `Cant find tape subtitle data` and plays nothing.
8. The vanilla recorder (stash panel or raid controller) then plays it like any
   other tape.
9. A tape that travelled inside a recorder has no item of its own, so in a raid
   the recorder's own list would be empty and nothing could be played after a
   restart. The list therefore adds the carried track itself when the recorder is
   equipped (`raid list offers the tape recorder <id> carries: <track>`).
10. Pressing play takes the recorder into the hands, and the hands animation
    instantiates the tape's world model from its template prefab. That bundle is
    not loaded in a raid for a tape like this, so the mod asks the raid's assets
    system for it while the recorder lists the tape
    (`tape model: asked the raid for N bundle(s)`). Once it is in, the animation
    runs unchanged and the tape is visible; while it is still loading the hands
    object is skipped so the setup cannot abort (see
    **The tape in the hands animation**).
11. Paints the tape label from the file's tags onto the model instance: the
    artist is smaller above, the title is larger below (see **The tape label**).

A tape is recognised by its template id: `jbx_` + template id must be a track
key of a file in the tracks folder. Vanilla tapes never match, so the mod does
not touch them.

### Tape state: the tape lives in the recorder

A loaded tape is not copied and not hidden in a slot. It **leaves the
inventory** and the recorder carries its identity:

- the recorder item is tagged (`upd.Tag`) with the track name, the same
  per-item field the game already stores and syncs in item descriptors. The
  game shows a tag as the item name, so a recorder that holds a tape reads
  `Кино - Группа крови` and not an id;
- the real tape item is detached on insert and kept alive in memory, so an
  eject returns the very same item (same id, same flags) instead of a copy;
- inserting a second tape returns the first one, then detaches the new one;
- a recorder that arrives already stamped re-seats its tape on the deck, so a
  recorder dropped mid-raid and picked up by another player still has a usable
  tape that can be played and ejected;
- a stamped recorder and a tape of the same track in the inventory are **two
  different tapes**: the stamp is the only record of what is inside, and it is
  never dropped just because a copy of that track is around.

The tag holds the track name, and that name leads back to the track: on load
the mod matches it against the `tracks` folder and gets the tape back. Both the
tag-derived name and the older file-name name are accepted, so a recorder saved
by an earlier build keeps its tape. A key form written by an older build (`jbx:`
plus the whole or the beginning of the 24 hex key) is still read, and the deck
rewrites such a tag as the name the first time it sees the recorder, so no id is
ever shown.

The game rebuilds an item when it is dropped and picked up, and the rebuilt
recorder comes back without **any** tag: this was measured, a short
`jbx:` stamp is lost exactly like a long name. The tag is not the thing that
survives that trip, so the mod keeps the detached tape and its track in a raid
hold, looks the live recorder up by id on every pass, and writes the stamp and
the deck back when the recorder returns. Opening the recorder panel does the
same from the hold. A recorder that leaves the raid in a profile still carries
its tag for the next session, which is what the stash deck reads.

The stamp is the state that outlives the raid. Nothing points back at the
player who loaded the tape, so the recorder behaves like gear: drop it, trade
it, insure it, and the tape goes with it. If the recorder is lost, the tape is
lost with it.

### Dropping a tape on a recorder

Dragging a tape and dropping it on a recorder in a raid plays that tape on it. The
recorder has no slot for the game to place the tape in, so the drop is turned
into the call the recorder panel's play button makes (`ItemUiContext.PlayTape`),
and everything after it is the normal path: the deck pass takes the item out of
the inventory and stamps the recorder, the raid deck holds the tape with the
recorder, and the profile report carries the new state to the server.

Two hooks watch for the combination, and the first one to recognise a mod tape over
a recorder suppresses the vanilla placement, which could only fail. The item view
being dropped onto reports the drop through `ProcessItem`; when a recorder with no
slots is not offered as a drop target at all, the end of the drag looks up the
item view under the cursor instead. The play itself is parked for 0.15 s instead
of starting inside the drop: the game finishes the drag after the handler returns,
and a playback started in the same frame was stopped again by that cleanup,
handing the tape straight back to the inventory. Log lines start with
`[Jukebox] drop <hook>:` (the hook is `target`, `source` or `cursor`) and are
followed by the usual deck lines.

The drop only works in a raid. Outside one the recorder belongs to the
stash/hideout, where a tape goes into it through the recorder panel and the
deck, so `RecorderDrop.Handle` recognises the pair, claims the drop and does
nothing (`drop <hook>: ... ignored, not in a raid`). Claiming it also keeps the
game from attempting a vanilla placement in a recorder that has no slot.

### Pause and Resume in a raid

The game's raid recorder has no pause control, so the mod adds **Pause** /
**Resume** to the recorder's right-click menu while that recorder is playing a
mod tape in a raid. The entry is added as a dynamic context interaction on
`ItemUiContext.GetItemContextInteractions` and only appears for the recorder
the mod is currently playing on.

The menu appends dynamic entries after its fixed buttons, which would put the
entry under Discard. The mod hooks `InteractionButtonsContainer.
CreateDynamicContextButton` and moves the entry above the Stop button. The Stop
button is recognised by the name of the sprite on its icon (`StopTape`, which is
the interaction's own name and does not depend on the game's language), with the
caption as a fallback, and the entry takes that button's sibling index. The same
hook gives the entry an icon - the button class (`ContextMenuButton`) draws icons
through an `Image`, and the pause bars and play triangle are small sprites drawn
once into textures at runtime, tinted with the Stop button's own icon colour.

A menu build leaves its buttons behind as children of the container, so the
container holds the buttons of earlier builds too; the search runs from the end
of the list so the newest Stop button wins.

Pause leaves the deck alone (the held tape and stamp do not move), pauses the
active `StudyItemPlayerOperation`, stops the recorder's audio source and
remembers the elapsed position. Resume restarts the audio from that position
and resumes the operation. The raid tape notification timer is held at its
paused value and its stop event is suppressed while paused so the timer cannot
end the tape; Stop (right-click Stop) still stops it as usual and clears the
pause state. The state is also cleared on a new play, raid end, and the normal
stop paths.

The recorder key (`M` by default) pauses and resumes instead of stopping while
a mod tape is on the recorder. The key can reach either the UI tree
(`ItemUiContext.TranslateCommand`) or the player-owner tree
(`PlayerInputTranslator.TranslateCommand`, whose vanilla handling is the
stop/play path); the mod hooks both plus the hands' `RecorderInputTranslator`,
consumes the command (`ETranslateResult.Block`) and toggles instead. A repeat
of the same press (same frame, or under 0.05 s apart) is consumed without
toggling, so one press never toggles twice while fast presses still count.

The pause state is armed as soon as the play is requested
(`PlayerOwnerInventoryController.PlayTape`), several seconds before the audio
actually starts after the hands animation, so the key never falls through to
the vanilla stop during that window. A press while the animation is still
running is remembered as a pending pause and applied the moment the audio
starts; pressing the key again before then cancels it. A stop nobody asked for
(death, teardown) is turned into a pause at the current position, so the next
`M` resumes the tape instead of running the vanilla stop that would hand the
tape back.

Every player in a raid, bots included, has its own `PlayerRecorderController`,
and a bot's death stops that bot's recorder controller through
`ActiveHealthController.Kill`. The stop handler therefore compares the
controller's inventory controller with the one the local play was armed on and
ignores stops from any other player, so killing a bot does not pause the tape.

A stop the player asked for (right-click Stop, `StopRecorderOperation`,
`StopTape`) clears the state as usual. That path does not send the game's own
stop signal (`PlayTape(null)`), so the mod also tells the deck to release the
held tape (`RaidDeck.Stop`): the next pass returns the tape to the inventory
and clears the recorder's stamp. With nothing of the mod's on the recorder,
the command is left to the game. The notification's key hint is retitled to
`Pause: (M)` / `Resume: (M)` to match.

Pausing does not itself call `StopTape`/`StopOperation`, so the raid deck is
not asked to release the tape. Each pause/resume logs `pause source`,
`paused`, `resume source` and `resumed` lines.

### Recorder volume

The recorder click menu gets one extra row with four small buttons: `25%`,
`50%`, `75%` and `100%`. The row sits between Pause/Resume and Stop. The
buttons are copies of the menu's own button template (icon hidden), laid out
in a `HorizontalLayoutGroup`; the active level is shown brighter than the
others. Clicking a step sets `RecorderPause.VolumePercent`, saves it to the
config, and sets the volume of the recorder `AudioSource` (and the mod's
fallback source) that is playing the mod tape. The level is applied again when
a tape starts or resumes, so a new tape uses the saved value. Only mod tapes
are affected; vanilla tapes and the game's master volume are untouched.

Each click logs `[Jukebox] recorder volume set to <n>%`. The row is built in
the same `CreateDynamicContextButton` postfix that moves Pause/Resume, and is
detached and destroyed in a prefix on `InteractionButtonsContainer.Show` so
the menu's button pool never sees it.

### The tape label

The text on a vanilla cassette is painted into its diffuse texture (`*_D`,
512x512), not a text component. The mod therefore ships one clean 512x512 base
per shell (the vanilla handwriting erased, paper and grain kept) and a baked
glyph atlas (Segoe Print Bold, 48 px, ASCII plus Cyrillic, digits and common
punctuation), embedded in the client DLL as raw resources.

At run time, for each mod tape:

- the artist and title come from `TrackCache` (the same tags that name the tape;
  the title falls back to the file name, a file without artist gets a single
  title line);
- the shell is read from the item's template prefab bundle tag
  (`item_info_recorder_tape_<tag>`), so `moreman_01/02` use the moreman base and
  `igor_01/02` the igor base;
- the label is drawn onto a copy of that base with a size that fits the safe
  white strip above the spool (x 52..408, y 249..309; max width 336 px, max
  height 58 px, title 40 down to 12 px, artist about 0.78 of the title);
- the finished texture is cached per tape id and given to the renderers of that
  one model through `Renderer.material` (a per-renderer copy). The shared
  prefab material is never changed, so vanilla tapes stay untouched and the
  five shell models keep their own look.

Hooks (each logs one line the first time it sees a mod tape):

- `ObjectsFactory.CreateItem(Item, ECameraType, IPlayer, bool)` postfix for
  inventory, stash and icon models. The game inlines the short
  `CreateItem(Item, bool)` overload into its callers, so only the long one is
  hooked;
- `RecorderHandsController.SetTapeObject` postfix in `RecorderHandsHooks.cs` as
  the fallback for the hands model, reading `_tapeObject` after the vanilla
  setup runs.

Log lines to look for:

```
[Jukebox] label hook: ObjectsFactory.CreateItem(Item,ECameraType,IPlayer,bool) fired for a mod tape
[Jukebox] label hook: RecorderHandsController.SetTapeObject fired for a mod tape
[Jukebox] label applied: tape=77f075 shell=day35 renderers=2 via CreateItem(Item,ECameraType,IPlayer,bool)
[Jukebox] label: no clean base for shell '...' of tape ...
```

If only the `SetTapeObject` line appears, the icon/stash path does not go through
`ObjectsFactory.CreateItem` in this build; the next hook would be the icon
creation path. The game caches item icons on disk, and SPTushonka keeps that
cache in `SPT_Runtime/user/sptappdata/live` (numbered `.png` files plus
`index.json`). An icon cached before a label or shell change is not rebuilt, so
a tape can still show its old icon. Close the game, delete `*.png` and
`index.json` in that folder, and start the game again: the icons are then made
again from the current models and labels.

### The profile is written by the server, so the mod tells it

The client moves items in its own copy of the inventory and the tag it writes on
the recorder is client-side too. SPT writes the profile from its own item list,
which never sees those changes: measured on a raid exit, the recorder in the
save had **no** `upd` and the "held" tape was still sitting in the stash, so the
next load put the tape back and emptied the recorder.

The client therefore reports the state to the server mod over the server's own
HTTP listener, one record per recorder:

```
GET /singleplayer/customjukebox/tape-state/<recorderId>/<hold|free>/<trackKey|->/<tapeItemId|->/<seq>
```

It is a dynamic route, so the record rides the path and there is no request
body: SPT de-shuffles the body of every POST outside a small set of paths, and a
path with no body cannot be mangled that way. It also means a report can be sent
by hand, from a browser or `curl -k`, while the game is closed. The reply is the
plain string `ok <accepted> <known>`: a dynamic route in SPT 5.0 casts the
handler result to `string`, and any other object becomes a null body that SPT
answers with a 404 even though the handler ran. What a report changed is in the
server log.

The server keeps the state in memory and applies it when it loads a profile and
again in a prefix on `SaveServer.SaveProfileAsync`, so whatever a raid merge did
to the items, the saved profile matches what the client last reported:

- `hold` - write the track name into the recorder's `upd.Tag` and remove the
  tape item the client took out. Applied on every save: it is idempotent, and it
  repairs a stamp that an item rebuild dropped.
- `free` - clear the stamp and put the tape item back with the id the client
  used, in a free stash cell. Applied once and recorded in
  `held-tapes-applied.txt`, so a tape sold afterwards is not minted again. A
  `free` line that names a tape the profile still has (the tape was played and
  handed back between two saves) is recorded as applied: it asks for state the
  profile already has.

`<seq>` is `DateTime.UtcNow.Ticks` and the server keeps the newest record for a
recorder, ignoring an older one. That is what makes the report safe to retry: a
timeout whose answer was lost cannot mint a second tape. The client writes each
record to a journal, `BepInEx/plugins/CustomJukebox/held-tapes-outbox.txt`,
before sending it and clears the journal line once the server answers; a report
the server never acknowledged (game closed, server down) is replayed on the next
start.

### Reading the state back after a restart

The tag is in the saved profile, but the rebuilt client item does not always come
back with a readable `TagComponent`: `upd.Tag` is in the save and
`CassetteStamp.Read` still finds no component on the new item. A recorder loaded
after a game restart therefore looked empty even though the server had stamped
it. The client reads the state back instead of trusting the rebuilt item:

```
GET /singleplayer/customjukebox/tape-list
```

The reply is the same five-field lines the state file holds, one per recorder
under a `#` header. It is read once at start after the journal is replayed, and
retried every 15 seconds until it succeeds. The lines are parsed with the journal
parser and kept per recorder; a recorder with no readable stamp is stamped from
the newest record, and `CassetteBay` and `RaidDeck` fall back to the same record
when they find a recorder without a tag. `TryServerTrack` takes the newer of the
server record and a pending local report, so a `free` the server has not
acknowledged yet cannot be overridden by the older `hold` still in its list.

Nothing on the game's main thread waits for that answer. `TryServerTrack` returns
what it has, which is nothing before the first read lands, and `CassetteBay`
repairs the stamps on the pass after a fresh read arrives instead of holding the
inventory screen open for it.

Like the report reply, the list reply is a plain string, and the listener
compresses `/singleplayer` replies with zlib but sends no `Content-Encoding`
header. The client skips the two-byte zlib header and inflates the rest with
`DeflateStream`, because the runtime has no `ZLibStream`. A `curl -k` check
decodes it the same way.

```
[Jukebox] tape state read from the server: 1 recorder(s)
[Jukebox] recorder 6b0f9b stamp restored from the server: bdc708
[Jukebox] recorder stamp 'Test Tone'
```

The server writes its own state to
`<game>\SPT_Runtime\user\mods\CustomJukebox\held-tapes.txt` in the same five
fields, once per recorder, so a server restart keeps the tape state. It is the
only writer of that file; a mailbox an older build left there is read once at
startup as the starting state.

Swapping takes one more step. Loading B while A is inside reports only the new
state, so the record for the recorder is `hold B` and nothing is left that names
A. The server keeps the state it last wrote per recorder in
`held-tapes-applied.txt` (`<recorderId> <seq> <hold|free> <trackKey> <tapeItemId>`)
and puts that tape back in the stash before it seats the new one. Eject, swap and
raid end all go through the same two states, so there is one rule: the profile
always holds the tape the recorder does not.

A processed line is logged as
`tape state (load|save): N stamped, N cleared, N removed, N created`, where
`created` counts tapes handed back to the stash. Deleting `held-tapes.txt` while
the server is stopped is safe (the mod treats the recorders as empty); deleting
`held-tapes-applied.txt` makes the server re-issue every pending `free` once, and
loses the record of a tape it has not handed back yet.

The implementation is a reconciler (`CassetteBay`) over the public vanilla
state, `PlayerRecorderController._insertedTapes`, not a Harmony patch on the
insert/eject handlers: those are `[InlinedInto]` the UI closures in this build
and patches on them would silently never run. The reconciler runs four times a
second, detaches/re-attaches items with the same container calls the inventory
operations use, and raises the matching add/remove events so open grids and the
recorder panel refresh immediately. Log lines: `tape left the inventory`,
`released tape`, `seated stamped tape`.

The stash and the hideout run the deck; a raid runs a different path. Pressing
play in a raid calls `InventoryController.PlayTape(tape, recorder)`, which
streams the audio and leaves the tape in the inventory. `RaidDeck` hooks that
call: play takes the tape out of the inventory and stamps the recorder, playing
another tape returns the previous one, and the stop signal (the same call with no
tape, also sent when the panel closes) puts it back. The end of a raid is the one
stop that is not an eject: the teardown calls `OnGameSessionEnd`, which the mod
hooks, and the stop that the same teardown reports afterwards leaves the tape and
the stamp alone, so the profile written on the way out keeps them. The hold is
retired instead of dropped, and the next raid adopts it for the same recorder and
writes the stamp back before the first swap is evaluated. The inventory screen
also asks a retired hold for a stamp the item rebuild dropped, but only reads
it: adopting the hold there used to let the raid pass run over the hideout
inventory, and a recorder whose tape was ejected in the hideout is retired from
the deck as well. Inventory changes are
deferred to the next 0.25 s pass so the audio path never sees the item move
underneath it. If the recorder leaves the inventory while it is playing, the
tape stays with it, which is what makes a dropped recorder carry its tape.
A returned tape goes into the containers the player actually
carries (equipment slots, pockets, vest, backpack) - each one is asked directly
whether it takes the item, because the controller's own search answered "no
free slot" in a raid while a pocket special slot was empty. While the recorder
is out of the inventory its hold is kept, and the live recorder is
looked up by id on every pass: picking the recorder back up re-stamps it and
re-seats its deck from that hold even if the item came back without its tag, and
a tape held for an earlier play is returned before a newly requested one is
detached. Log lines: `raid play request`, `raid recorder ... holds`, `raid
recorder ... released tape`, `recorder ... left the inventory`, `stamp
restored`, `raid ending: loaded tapes stay with their recorders`, `carried ...
into the new raid`. What a raid cannot do yet is take the tape back out of a
stamped recorder picked up from someone else: the stamp is kept, and the stash
deck is where such a tape comes back out.

### The tape in the hands animation

Pressing play in a raid again takes the recorder into the hands, and
`RecorderHandsController.SetTapeObject` builds the tape's world model from the
template's prefab. A mod tape is a clone of a vanilla quest tape, so that prefab
is the vanilla tape's bundle - and a raid only loads the bundles of the items it
starts with. A tape that travelled inside a recorder has no item, so the bundle
was not in the raid's asset graph: the instantiation threw
`...bundle is not loaded`, the hands setup aborted, and the animation never ran
(`LateUpdate` then spammed null references through `MouseLook`).

`TapeModel` removes the cause instead of working around it. It reads the bundle
paths off the tape template (`AllResources`, which includes the prefab), and
retains them on the raid's assets system
(`GameWorld.ObjectsFactory.EasyAssets`) as soon as a stand-in tape is built -
that is, while the recorder panel is still listing its tapes, seconds before the
player presses play. The retain is what schedules the load; nothing blocks the
main thread. The tokens are held until the raid ends, because a dropped token
releases the bundle again.

The hands hook then lets the vanilla path run when `IsAssetLoaded` answers true,
and skips the object only while the bundle is still arriving, which keeps the
hands controller working exactly as it did before. Log lines:
`tape model: asked the raid for N bundle(s)`,
`tape ... has a model: the hands object is built`,
`tape ... has no model yet: the hands object is skipped`, and
`released N tape model token(s) at the end of the raid`.

The vanilla stash panel starts a study operation when a tape plays and leaves it
running for the tape's whole duration, even after the panel is closed. While the
panel is hidden its AudioSource is disabled, so every progress tick made the
game call `Play()` on it and log a warning with a stack trace - hundreds of
lines per second, which can stall the game during a raid load. The mod ends the
operation of a tape that is replaced or whose panel was closed, and skips the
progress update while the panel cannot play.

The id is `md5("customjukebox|" + lowercase file name)`, first 24 hex chars.
Both assemblies compute it independently and must stay in sync - that is the
only contract between them. Because the id comes from the file name and not
from the tags, editing tags does not orphan tapes you already bought.

---

## Memory

Decoded audio stays in RAM as float samples: a 5 minute stereo track costs
roughly 105 MB. The client keeps the least recently used clips only up to a
budget (default **512 MB**). The tape that is currently playing is never
released, and neither is anything used in the last 30 seconds. A released tape
is decoded again the next time you play it.

A single track is capped at 20 minutes; longer files play the first 20 minutes.

---

## Adding music

Drop files into:

```
D:\Games\SPT-5.0-BE\BepInEx\plugins\CustomJukebox\tracks\
```

Restart the **server**, then the **game**. A file added without a server
restart gets no tape; a file added without a game restart is not indexed. The
first play of a tape decodes it, which can take a moment for a long track -
inserting the tape starts decoding early, so the usual insert-then-press flow
is ready by the time you press play.

Supported: `.mp3`, `.wav`, `.flac`, `.m4a`, `.wma`. OGG is not supported because
Windows Media Foundation does not decode it. Anything longer than 20 minutes is
played truncated so a long mix cannot exhaust memory.

Removing a file stops new tapes from being created, but tapes already bought
stay in your profile and will play silence. That is expected - item ids are
persistent.

---

## Configuration

`user/mods/CustomJukebox/config.json` (created on first server start):

```json
{
  "TracksPath": "D:\\Games\\SPT-5.0-BE\\BepInEx\\plugins\\CustomJukebox\\tracks",
  "Price": 15000
}
```

`BepInEx/config/com.eye.customjukebox.cfg`:

```ini
[General]
PlayFallback = true

[Audio]
MaxCachedMegabytes = 512
VolumePercent = 100
```

`PlayFallback` assigns the clip straight to the recorder `AudioSource` if the
game ever fails to resolve it through `AudioTapesCollection`. Leave it on; it
only fires when the normal path produced an empty clip.

`MaxCachedMegabytes` is the decoded-audio budget described above. `0` keeps
every decoded clip for the whole session.

`VolumePercent` is the playback volume of a mod tape on the recorder (25, 50,
75 or 100). The recorder click menu changes the same value.

---

## Building

.NET 10 SDK is not installed on this machine, only 9.0.305, while SPT 5.0
assemblies target .NET 10. `build.ps1` works around that by invoking Roslyn
directly against the installed .NET 10 runtime assemblies
(`C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.9`).

```powershell
cd C:\Users\Eyeffect\Fun\CustomJukebox
.\install.ps1            # build + deploy
.\install.ps1 -SkipBuild # deploy existing build
```

If you install the .NET 10 SDK later you can delete the Roslyn workaround and
use the two `.csproj` files normally.

---

## Verifying it worked

Server log (first start):

```
[CustomJukebox] patches applied: routing, placement, fixup, locale, tape state
Mod: com.eye.customjukebox added item: <id> to database
[CustomJukebox] tape ready: Кинo - Группа крови (jbx_<id>) artist=Кинo album=-
[CustomJukebox] type <id>: Item -> Item questItem=False parent=54009119af1c881c07000029
[CustomJukebox] slot lists for <id>: 23 filter(s) now take the tape
[CustomJukebox] verify <id>: questConditions=0 completableConditions=0 personal=False questItem=False tapeId=jbx_<id> subtitles=TapesSubs/jbx_<id> transcript=TapesText/jbx_<id> tapesEntry=True handbook=True handbookParent=65bcab6877b93a04772ae2d8 locale=True
[CustomJukebox] 2 tape template(s) exempt from quest stash routing
[CustomJukebox] served locale 'en': entries=... name=True description=True transcript=True transcriptLen=...
[CustomJukebox] 2 tape(s) added to Ragman's assort
```

Client log (`BepInEx/plugins/CustomJukebox/jukebox-client.log`):

```
==== 2026-12-16 12:31:04 custom jukebox 1.3.1 ====
12:31:14.402 INFO [Jukebox] 1.3.1: tape drop, carried tape playback, raid pause/resume, tape labels, recorder volume
[Info   :Custom Jukebox] [Jukebox] loaded, tracks folder: ...
[Info   :Custom Jukebox] [Jukebox] tape state route: https://127.0.0.1:6969/singleplayer/customjukebox/tape-state
[Info   :Custom Jukebox] [Jukebox] tape state read from the server: 1 recorder(s)
[Info   :Custom Jukebox] [Jukebox] indexed 2 track(s), 1 named from tags, in ...
[Info   :Custom Jukebox] [Jukebox] heartbeat: main thread in 'idle'
[Info   :Custom Jukebox] [Jukebox] decoding kino-gruppa-krovi.mp3 -> jbx_<id> (playback)
[Info   :Custom Jukebox] [Jukebox] ready: kino-gruppa-krovi.mp3 -> jbx_<id> (286.7s, 44100 Hz, 2 ch)
```

Every line the mod writes also goes into this file, appended across launches and
flushed one line at a time, with a timestamp and the build that wrote it. BepInEx
keeps one `LogOutput.log` per install and rewrites it, so a test whose result
matters has to be read here: the second line names the build, and that is what
tells a fresh build apart from one the game loaded before the copy.

A drag of a tape is logged whether or not the mod acts on it:

```
[Jukebox] drag end: tape 266de5 over RecorderItem/6526909b539ee574cb624991
[Jukebox] drop source: tape 266de5 onto recorder 6b0f9b, playing after the drop
[Jukebox] drop source: playing 266de5 on recorder 6b0f9b
```

`drag end: ... over <no target>` means the item under the cursor was not offered
to the drag at all; `no recorder in ...` means the target was some other item;
`got a plain item ...` means a recorder was hit but the dropped item is not one of
this mod's tapes. Each of those is a different fault, and none of them used to be
visible in the log.

In a raid the play call only inserts the tape; the game starts the audio from
`PlayerRecorderController` a few seconds later, and it asks
`AudioTapesCollection.GetAudioClip` for the clip exactly once. A tape whose clip
is still decoding at that moment is silently not played, which is why the first
drop after a game restart was mute: nothing had asked for that clip yet. The play
entry points now queue the decode as soon as a tape is asked for, and the clip
lookup decodes on the spot as the last resort, so the clip is there when the
recorder starts the tape. A raid recorder also starts a tape through
`PlayerInventoryController.PlayTapeAudio` without going through `PlayTape` (its
own button replays the tape it holds, and a finished tape hands over to the next
one); that entry point counts as a play as well, so the deck takes the tape and
the recorder is never heard playing a tape that is still lying in the inventory.

`heartbeat` is written every 20 seconds from a thread of its own, and it names
the per-frame step the main thread is in (`idle`, `poll`, `study`, `drop`,
`bay`, `raid`, `pause`, `tapes`, `keep`). A frozen game stops every other log line in the file at
once; the last heartbeat then says which step was running when it froze, which is
what makes a freeze attributable instead of a guess.

When a tape goes into a recorder, the client reports the state and the server
applies it on the next save:

```
[Jukebox] tape state queued: 6b0f9b hold bdc708 <tapeId> <seq>
[Jukebox] tape state reported: 1 recorder(s)
[CustomJukebox] tape state reported: recorder 6b0f9b... hold bdc708... 6b1c3a... (639328353842287398)
[CustomJukebox] tape state (save): 1 stamped, 0 cleared, 1 removed, 0 created
```

A report that does not get through is logged at most twice a minute and stays in
the client journal until it does:

```
[Jukebox] tape state post failed: HttpRequestException: ...
[Jukebox] tape state not reported yet (1 waiting): https://127.0.0.1:6969/singleplayer/customjukebox/tape-state; kept in the journal and retried
[Jukebox] tape state journal replayed: 1 recorder(s) waiting
```

When you press play in a raid:

```
[Jukebox] AudioTapesCollection.GetAudioClip intercepted (first call: 'jbx_<id>')
[Jukebox] served jbx_<id> from the clip cache (286,7s)
[Jukebox] PlayerInventoryController.PlayTapeAudio tapeId=jbx_<id> cached=True clipLength=286,68s recorder=<id>
[Jukebox] PlayTape tapeId=jbx_<id> clip=jbx_<id>
```

When the recorder builds its tape list:

```
[Jukebox] tape item jbx_<id>: class=Item quest=False templateClass=ItemTemplate
[Jukebox] FindTapes(inventory): scanned=<n> vanilla=0 added=1 total=1
[Jukebox] shadow tape ok id=<item> tapeId=jbx_<id> name='<locale key>'
[Jukebox] tape model: asked the raid for 1 bundle(s): assets/content/items/infosubject/item_info_recorder/item_info_recorder_tape_<vanilla tape>.bundle
[Jukebox] raid list offers the tape recorder <id> carries: <track>
[Jukebox] tape <track> has a model: the hands object is built
[Jukebox] tape <track> has no model yet: the hands object is skipped
[Jukebox] released 1 tape model token(s) at the end of the raid
```

When a tape goes into the recorder and comes back out:

```
[Jukebox] recorder context: controller=PlayerOwnerInventoryController lobbyLogic=False
[Jukebox] raid play request tape=<track> recorder=<id>
[Jukebox] raid recorder <id> holds <track> (tape left the inventory)
[Jukebox] raid recorder <id> released tape <track>
[Jukebox] item <id> goes to the carried inventory (<container>)
[Jukebox] item <id> goes to the equipment (<container>)
[Jukebox] item <id> goes to the stash (<container>)
[Jukebox] item <id> goes to the sorting table (<container>)
[Jukebox] recorder <id> left the inventory with tape <track>
[Jukebox] recorder <id> stamp restored to <track>
[Jukebox] recorder <id> stamp restored from the deck: <track>
[Jukebox] recorder <id> stamp restored from the retired deck: <track>
[Jukebox] deck hold for recorder <id> retired: the tape was handed back outside a raid
[Jukebox] raid ending: loaded tapes stay with their recorders
[Jukebox] recorder <id> carried <track> into the new raid
[Jukebox] recorder <id> shows no stamp here (profile id <id>)
[Jukebox] cassette controller type=PlayerOwnerInventoryController
[Jukebox] recorder <id> holds <track> (tape left the inventory)
[Jukebox] recorder <id> holds <track> (returned <track>)
[Jukebox] recorder <id> released tape <track>
[Jukebox] recorder <id> seated stamped tape <track>
[Jukebox] recorder <id> stamp rewritten as '<track name>'
[Jukebox] recorder stamp '<track name>'
```

`raid recorder ... holds` means the played tape was detached in a raid and the
recorder was stamped; `raid recorder ... released` means it is back in the
inventory (stop, or another tape was played); `recorder ... left the inventory`
means the recorder was dropped or lost while playing, so the tape stays with it;
`stamp restored` means the game gave the recorder back without its tag and the
hold rewrote it (`... from the deck` when the recorder panel is what asked for
it, `... from the retired deck` when the hold outlived the raid and only
supplied the name); `deck hold ... retired` means a tape was ejected through
the hideout deck, so the hold the raid left behind no longer describes that
recorder; `raid ending ...` is the session end where the tape stays inside, and
`carried ... into the new raid` is that hold being adopted by the next raid;
`shows no stamp here` is a recorder the inventory screen saw without a stamp in
this session, which is how a stamp that did not survive extraction shows up in
the log. The `cassette ...` lines are the stash deck: `holds ... (tape left the
inventory)` means the cassette was detached and the recorder was stamped;
`released` means it is back in the inventory; `seated` means a recorder that
arrived with a tape inside (previous raid, or picked up from another player) had
its deck populated again; `stamp rewritten as` means an older key stamp on the
recorder was replaced with the readable track name.

The mod remembers the container a tape came from and puts it back there. When
that container is gone (a new raid, or a tape rebuilt from the stamp), it asks
the containers the player carries, one at a time, in the same way a grid or
slot answers a drag, and it asks every slot before any grid: a tape that fits a
pocket special slot goes there instead of into the secure container, which is
otherwise the first grid a walk of the equipment meets. The controller's own
search for a free slot does not look inside the pockets or the secure container,
so a swap in a raid answered `no free slot for item ...` and the tape stayed
out of the inventory. The same failed return also blocked a second tape: the
swap waits for the first tape to land somewhere, so nothing was taken out of the
inventory. `goes to ...` is that search naming the home it found: `the stash`,
`the sorting table`, `the carried inventory` in a raid, or `the equipment` when
the stash is full.

Putting a tape back uses the game's own `AddAndRaiseEvents`, which adds the item
and raises the add and refresh events together, so the open grid shows the tape
at once instead of after the inventory screen is closed and opened again. Doing
the add and the event by hand left the grid stale, and it also caused
`SearchableSlotView ... can't process SafeOnItemAddedInvoke` errors when the tape
went back into a pocket special slot.

In a raid the mod also keeps the recorder's deck in step: `raid deck shows` means
the stand-in tape was put on the deck so the panel reads loaded, and
`raid deck cleared` means it was taken off when the tape went back. Without this
the panel kept the old name after a stop or after the recorder was picked up
again.

The title shows the track name from the audio tags (for example
`Кино - Группа крови`), not the raw `jbx_<id>`. The client reads the same
title/artist tags the server does, so a tagged file is named the same on both
sides; a file without tags falls back to the cleaned file name
(`kino-gruppa-krovi` becomes `Kino Gruppa Krovi`).

A mod tape has no entry in the game locale, so the game falls back to the tape
id. The mod answers the name where the game asks for it, in one place
(`TapeNames.Resolve`):

- `LocalizationExtensions.LocalizedName` and `LocalizedShortName` (the
template id overloads; the `Item` overloads are inlined in this build) return
the track name for a mod tape, so the item title in the inventory and the lists
is right;
- `LocalizationManager.LocalizedValue` answers the same key when the locale
dictionary has no entry for it.

The line `locale key '<raw>' -> '<title>'` records the change. The name of the
recorder itself comes from its tag, see the tape state section above.

`scanned` is the number of distinct items the list search walked. A line with
`added=0` while a tape is inside a recorder is expected: that tape is no longer
an inventory item, so it is not listed. Vanilla does not list the inserted tape
either. The first `FindTapes` of a session, made while the tape is still in a
pocket or the stash, shows `added=1`.

The first play after a game start can log `clip=<null>` even though the clip was
already decoded and served (`cached=True`, full length): the vanilla raid call
returns before the panel's audio source holds the clip. In a raid the game plays
the tape itself, so the fallback stays quiet and logs
`fallback skipped for jbx_<id>: the game is already playing it`. Starting both
copies played the track twice and sounded like a mess. The fallback only runs
when the game started nothing, and then logs `fallback playback started`.

The mod no longer hooks the raid world teardown. The game reported the same
teardown thousands of times per frame, which ran a full inventory walk each time
and filled the log with `raid world gone` lines. The reconcilers now work only
from their own timer, and a hold from an old raid is dropped when a new raid
plays a tape through the same recorder.

A line `[Error] Cant find tape subtitle data` from the game means the stand-in
tape has no template id. That build plays no sound.

If the raid tape overlay shows a duration of `0` and closes immediately, the
clip existed but had no samples - that is the asset-sweep case above, and the
next build reports it as `cached clip ... went stale, queueing a re-decode`.

`[Jukebox] failed to decode ...` names the reason: unsupported codec, no audio
stream, or `AudioClip.Create` failing. The last one would mean this IL2CPP build
stripped the audio ICalls as well, and no clip can be built at all.

Tapes are ordinary stash items. If an older build left one in the quest stash,
the server moves it back into the normal stash the next time the profile is
loaded (log line: `moved N tape(s) back to the stash`).

---

## Known limits

- Audio is 2D (attached to the recorder UI source), not positional world sound.
  In SPT that is fine; other "players" do not exist.
- In a raid the game starts the tape through the inventory audio path
  (`PlayerInventoryController.PlayTapeAudio`), not the hands controller's
  `StartPlayingAudioClip`. The hands animation still runs (and now shows the tape
  model, see **The tape in the hands animation**), but it is not what plays the
  sound.
- Tapes are cloned from five vanilla shells picked by a stable hash of the
  track id, so a custom tape looks like one of those five cassettes (never the
  "For the BEARs" shell), with the tag text painted on its label. The label
  texture is per model instance; the item icon uses the same model path only if
  the game builds its icon through `ObjectsFactory.CreateItem`.
- The tape's model bundle is requested when the recorder lists the tape. Pressing
  play in the same instant takes the old path for that one attempt (the object is
  skipped, audio still plays); a second later the bundle is in and the animation
  shows the tape.
- The pocket special slot and the secure container accept a mod tape because the
  server adds the tape id to their item lists. Any other container with a fixed
  list still refuses it, because the mod does not touch lists it was not asked
  about.
- A stand-in tape is detached from your inventory. It works for the recorder
  list, the stash panel and playback. Anything that asks the game to store that
  tape object itself (for example an item move aimed at the stand-in) cannot
  succeed, because it does not live in any inventory.
- A tape handed back in the hideout exists immediately on the client and in the
  profile at the next save (same item id, a stash cell the server picks). Until
  that save the item is still unknown to the server, so dragging it in that
  window can be refused; the tape itself is not lost.
- The tape list scans your equipment flat and the stash as a tree. A tape inside
  an item case or a backpack in the stash is listed. A tape that is inside the
  recorder has no item of its own, so it is not scanned; in a raid the list adds
  the carried track itself, so it can still be played after a restart.
- No track list UI beyond the vanilla recorder panel: it shows the tape name,
  progress and the text track (title, then artist/album for custom tapes).
- Vanilla tapes remain untouched and still carry their quest conditions.
- A tape bought before this build is still in your profile. Its template now
  reports the plain item type, so it becomes an ordinary item by itself.
- Files are decoded one at a time on a background thread. A very large playlist
  costs decoding time, not permanent RAM (see Memory).
- OGG is unsupported: Windows Media Foundation has no Vorbis decoder.
