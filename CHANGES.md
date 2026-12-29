# JimsProxy Changelog

A fork of [WowLegacyCore/HermesProxy](https://github.com/WowLegacyCore/HermesProxy) (archived November 2024), adapted for the Classic 1.14 Launcher with emphasis on diagnostic visibility for fixing translation bugs against Twinstar/Kronos servers.

## Entry template

```
## YYYY-MM-DD — Brief title
**Issue:** what was wrong (with log evidence if available)
**Change:** what was changed, where (file paths)
**Verification:** how we confirmed the fix
```

---

## 2026-12-28 — Login: draw the client's secret again when a login number would read differently on different servers

**Issue:** A login with the right account and password failed now and then: "invalid password" in the game, or stuck until the 15 s handshake timeout, and fine on the next try. Seen with the launcher's Auto-Login, which hands the client the same saved login each time; the logs of this PC hold five refusals at the proof step for a saved login since July and nine handshake timeouts. The proxy does the 1.12 login (SRP6) against the login server itself. About one draw in fifty gives one of its numbers a zero byte at one end, and login servers read such a number in two ways: at full width, as the 1.12 client does and as vmangos does since 2026-11-03 (its commit ceda147ab), or with the zero bytes at the top trimmed off, as vmangos did before. The proxy hashed the numbers trimmed, padded a short shared secret at the wrong end, and sent a public key with a zero top byte one byte short. What each of the five values led to:

| Value with a zero byte | Full-width server (vmangos today) | Trimming server (vmangos before 2026-11-03) |
|---|---|---|
| Public key A, top byte | proof packet a byte short, the server waits | the same |
| Shared secret S, top byte | refused | refused |
| Shared secret S, low byte | refused | accepted |
| Session key, top byte | refused | accepted, but the server's answer is not the one the proxy expects, so the proxy reports a failed login |
| Proof, top byte | accepted | accepted, with the same mismatch of the answer |

Xian55/HermesProxy fixed this on 2026-10-31 (b8b1aae0); the redraw is ported from there. Whether the three refusals of 2026-12-28 had this cause is not known: the log does not record the numbers of a failed login, and three in seventeen starts is more than this gives.

**Change:**
- `Auth/LegacySrp6.cs` (new): the client's half of the login. It draws the client's secret again, up to 64 times, until the public key has 32 bytes, the shared secret has 32 bytes and no zero low byte, and the session key and the proof have no zero top byte. Every value then reads the same to both kinds of server, so the proxy does not need to know which kind it is talking to. For a draw without such a value the result is what the proxy computed before.
- `Auth/AuthClient.cs`: the challenge handler uses it, and the session key is kept as its 40 bytes.
- Not changed: the server's own public key B with a zero top byte, one challenge in 256, is still hashed trimmed. A trimming server accepts that and a full-width server refuses it. That needs a new challenge over a second connection or a rule per server type, and is left to a change of its own.
- Both protocols.

**Verification:** `LegacySrp6Tests` (13), all from seeded draws. 3,000 logins are accepted by a model of each kind of server, written from vmangos's source before and after that commit. A replay of one flawed draw of each of the five kinds shows that each is thrown away and that the next draw gives exactly what the old code computed. Five tests show what each flawed draw led to with the old code, as in the table. With the redraw disabled 3 tests fail; with only the public key check disabled 2 fail. Not checked in game yet: every login runs through this, so one login on each server is the check.

## 2026-12-21 — Remember another player's level from seeing them

**Issue:** The 1.14 answer to a name query carries the player's level; the 1.12 one does not, so the proxy fills it from its own record of that player and sends 1 when it has none. It had a level only for the player's own characters, for guild members and for players a /who had listed, so the answer for anyone else said level 1. Race, class and sex are already taken from the player's own data when they come into view ("class on sight"); the level was not. vmangos/HermesProxy keeps it (e01fca1d). Nobody has reported anything, and no visible effect is known.

**Change:** `World/Client/PacketHandlers/UpdateHandler.cs`: when a player's level field arrives (on sight, or when they gain a level in view) it is stored in the player cache beside race, class and sex. Both protocols: it is an ordinary 1.12 player field.

**Verification:** `PlayerClassOnSightTests`, 4 new cases through the real update and name query handlers: a player seen is on record with their level; the name answer for them carries it; a level gained in view replaces it (these three fail without the change); a player never seen still gets 1. Not checked in game: there is nothing known to look at.

## 2026-12-28 — bundle-info.json: a build says which protocols it supports

**Issue:** The launcher shows which protocols a bundled proxy supports: Kronos always, and stock vmangos when the build has it complete. A bundle did not say, so the launcher had to go by the version number (5.2.5-beta.2 or newer shows both).

**Change:**
- `bundle-info.json` (new, repository root): `protocols` lists the `ServerType` values the build fully supports, now `Kronos` and `Generic`. It is meant to be copied into the bundle's `manifest.json` by the script that packages a bundle, which lives in the launcher's repository. A tag without the file is judged by its version, as before.
- `README.md` (Building from Source) says what the file is for.
- Nothing in the proxy reads the file and nothing that is built changes. Both protocols.

**Verification:** The file parses as JSON, and each value is a `ServerType` word the config reader accepts under that exact spelling. The version the launcher uses for older bundles fits the record: the five vmangos-only fixes of December (#595 #597 #598 #599 #601) first shipped in v5.2.5-beta.2, which is the same tree as v5.2.5. Not checked in game: nothing in the proxy changes.

## 2026-12-28 — A config without a PacketsLog line means off; ServerType "Standard" is read as "Generic"

**Issue:** Two things a hand-edited config could do without anyone noticing. (1) A config with no `PacketsLog` line turned packet logging ON: the proxy's fallback for a missing line was `true`, while the shipped config says `false` and the launcher shows a missing line as off. Such a config wrote captures every session, two files per session since the server side is captured as well. (2) The launcher shows the stock vmangos protocol as Standard vMaNGOS. The config value for it is `Generic`, and anything else ran as Kronos, so a player who typed `Standard` got the Kronos protocol on a vmangos server. On the first point this fork differs from both reference proxies on purpose: they keep packet logging on by default, this fork has shipped it off since v5.2.0 (August 2026), and the fallback in code was the one place that still said on.

**Change:**
- `Configuration/Settings.cs`: a missing `PacketsLog` line means off (`PacketsLogDefault`). A line that says true or false is read as before. A value that is neither (empty, `1`, `yes`) falls back like a missing line, so it means off now too, with the console warning it always had.
- `Configuration/Settings.cs`: `ParseServerType` reads `Standard` as `Generic`, in any case. `Kronos`, any other value and a missing line stay Kronos. The launcher keeps writing `Generic`.
- `HermesProxy.config` and `docs/configuration.md` say both.
- Both protocols: this is how the config is read, before any connection.

**Verification:** `ConfigHandEditTests` (17): a config without the line reads as off through the real config reader, a line is read as written, a value that is neither true nor false reads as off, `Generic` and `Standard` in several spellings give the vmangos protocol, and `Kronos`, an empty value, another word and no value give Kronos. Not checked in game: nothing changes for a config whose `PacketsLog` line says true or false and whose `ServerType` is `Kronos` or `Generic`, which is every config the launcher or the installer wrote.

## 2026-12-28 — GetMSTime reads its start before the tick (a test that failed at random on the build server)

**Issue:** `SteadyClockTests.GetMSTime_CountsOnTheSteadyTick` (#600) failed once on the build server, on a commit that did not touch it: range 4294967295 to 0, value 0. The test read the tick first and the start second. The start (`Time.ApplicationStartTickCount`) is set when the class is first used, which is at that second read, so when the test was the first user of the class and the tick moved in between, its "before" came out as -1. `GetMSTime()` itself read in the same order, so the first call in a process could return a negative difference wrapped to about 4.29 billion. In the proxy the first call is the network thread's first tick at startup, before any session exists; that loop only measures its own duration and treats a larger old value as a wrap, so a wrapped first value does no harm there. Nothing has been reported.

**Change:**
- `Framework/Util/Time.cs`: `GetMSTime()` reads the start into a local first, then the tick. The value is the same in every case but that first call.
- `HermesProxy.Tests/Framework/SteadyClockTests.cs`: the test reads the start first, and a second test pins that a call is never before its start.
- Both protocols. Nothing in game changes.

**Verification:** With the start slowed down by 40 ms (so the tick always moves while it is set) and the old order, the first call of the real function returned 4294967249 and the new test failed; with the new order it passed. A standalone program shows the same on .NET 10, Debug and Release: -62 and -78 ms with the tick read first, 0 with the start read first. `SteadyClockTests` (2). Not checked in game: nothing visible changes.

## 2026-12-28 — Unit scale: one rule for every creature, pet and summon, the same for owner and onlooker

**Issue:** Since #573 a player or a humanoid NPC is sent its 1.12 `SCALE_X` divided by the display factor the 1.14 client multiplies in itself. Every other unit was still sized by the May 2026 per-case code, which rested on the idea that the 1.12 client multiplies the display scale in as well. It does not: a 1.12 client draws the server's `SCALE_X` as it is. Measured on Kronos PTR on 2026-12-23, the same units on a 1.12 client and on a 1.14 client through the proxy (server value / drawn on 1.12 / drawn on 1.14): Lava Crab 0.3 / 0.30 / 0.10, Loch Crocolisk 0.7 / 0.70 / 0.44, Jade Ooze 2.0 / 2.00 / 2.60, a warlock's felhunter 0.7 / 0.70 / 0.49, an unbuffed Winterfall Pathfinder about 1.2 times its 1.12 size. Not reported by players; found while checking the battle standard of #608. Five causes:
- the strip rule only undid the doubled display scale when the server's value sat close to the display scale, and sent a creature with any other value (a Lava Crab, a Loch Crocolisk, most bosses with their own scale) at the wrong size;
- the "1.12 display scale" table (`CSV/CreatureDisplayInfoVanilla.csv`) was the game's unpatched base copy: 140 displays carried a scale Blizzard changed in later patches, and every display above 12829 was missing;
- the forced values for Winterfall furbolgs and the Crushridge model, set by eye in May;
- the 1.14 client's own rules for a creature with a pet family were not accounted for: it does not draw one below its family's scale for its level, and for a pet it takes the family scale in place of the display scale, so every pet was sized twice;
- anything the player had summoned took the pet path, so its owner and an onlooker were sent different sizes: a Hyacinth Macaw drew at a quarter of its size for its owner, a battle standard at 1.5 times.

**Change:** One rule for every unit (`World/UnitScale.cs`, unchanged in substance): send `SCALE_X` divided by the client's own factor. Both 1.12 server types (Kronos and Generic).
- `World/Client/PacketHandlers/UnitScaleHandler.cs`: `TranslateUnitScale` now covers every unit. The factor's inputs are the unit's display, level and pet number and its creature template's family; nothing depends on who summoned the unit, so owner and onlooker get the same value. The scale is re-sent when the display, the level or the pet number changes.
- A creature's family is only in its query answer, and the client stops asking once it has cached one, so the proxy asks the server itself for a template it has not seen (`RequestCreatureTemplateForUnitScale`), re-sends every waiting unit when the answer arrives (`ResendUnitScalesForEntry`, called from `QueryHandler`), and asks again after 5 s without an answer. An entry the server has no template for is not asked again, and a world change forgets the waiting units and the unanswered asks (`ClearUnitScaleAsks`, from `MovementHandler.HandleNewWorld`).
- `CSV/CreatureFamilyByEntry1.csv` (new: the 656 creatures of the vmangos world database that have a family, `scripts/gen-creature-family-csv.py`): the family the proxy assumes for an entry until the server's answer. The client keeps creature answers across sessions and the proxy does not, so without it the first beast or pet of each entry after a proxy start would be drawn at the wrong size for a moment and then resize. The server's answer wins: a waiting unit is re-sent only when the answer changes its size.
- `GameData.CreatureTemplates` is a `ConcurrentDictionary` now: it is read on every unit scale update while another session of the same proxy process may be storing an answer.
- Removed: the May NPC and pet branches in `UpdateHandler.cs` with their tables (the strip rule, the 31 exemptions, the forced baselines and override, the hunter and warlock constants, the two model ratios, the unused mesh table), `QueryHandler.ResolvePendingPetScalesForEntry`, `CSV/CreatureDisplayInfoVanilla.csv` and its loader, `GameData.GetPetFamilyScale`, and the pending pet state in `GlobalSessionData`.
- Removed the filter that hid three scale auras (8269, 17038, 17205) on creatures. The size of such an aura already arrives in `SCALE_X` and neither client adds one of its own; the aura's icon now shows on those creatures.
- Events: `unit.npc_scale.applied`, `unit.pet_scale.applied` and `unit.pet_scale.resolved_after_template` are gone. `unit.scale.translated` (DebugOutput) covers every unit and adds level, family and pet; `unit.scale.template_resent` (DebugOutput) marks a re-send; `unit.scale.unknown_display` (always on, once per display per session) marks a display the client's tables do not hold, whose scale passes through.
- Unchanged: the tauren display rows, corpses, game objects, and the player collision-height packet.
- This differs from both reference proxies (Xian55 and the vmangos fork), which leave `SCALE_X` in the object scale and send `UnitData.DisplayScale = 1 / display scale`. This proxy dropped that write in May 2026, after it left a humanoid NPC oversized in game. The division here uses the whole client factor, with the race model, family and pet terms that the reference formula does not have.

**Verification:** `UnitScaleDispatchTests` (18, through the real `SMSG_UPDATE_OBJECT` and `SMSG_QUERY_CREATURE_RESPONSE` handlers): a creature with no family, a family beast, a pet, a beast that becomes a pet, a level-only update, a template that arrives late (two waiting units re-sent, one query sent), an entry the shipped table knows (sized right at first sight, nothing re-sent when the answer agrees, re-sent when it disagrees), an entry the server has no template for, a world change, a hotfixed display, and owner against onlooker for a companion, a battle standard, a pet and a small summon. With the rule cut back to the #573 scope, 10 of the first 14 fail; with the shipped table, the masked-answer cleanup and the world-change clear switched off, the 4 tests for them fail. `UnitScaleTests`: the handler-level inputs with and without a template, the ask-again rule, and the write audit (one write of the 1.12 value in `UpdateHandler.cs`, two in `UnitScaleHandler.cs`). Replay through the real handler of 24,783 rows (every creature and display of the vmangos world database for 1.12, and every creature, player, pet and summon sighting in 1,693 logged sessions): on beta 2,795 rows were not drawn at the server's size (32,091 of 797,316 logged sightings); with this change 2 are not, both on the one creature model whose mesh differs in the Classic client. Query volume: in 1,158 logged sessions the proxy's own creature queries would have peaked at 28 in one second (17 or fewer in 99% of sessions). Full suite 1,696 passed. In game on the fix build (Kronos, 2026-12-28, a 1.14 client, 36 minutes including Stormwind): 28 readings of 18 different units, every one drawn at exactly the server's size. Among them a Lava Crab (sent 3.0, the client's own 0.1, drawn 0.30; 0.10 before), another player's level 48 hunter pet seen by an onlooker (sent 0.9942, the client's pet scale 0.9186, drawn 0.9133), the player's own companion pet (0.5), creatures with display scales from 1.0 to 2.2, and players on foot and mounted. The proxy asked the server for 84 creature templates, at most 6 in one second; there was no disconnect, and no unit was re-sent after its template arrived. Not checked in game: a pet seen by its own owner, a wild beast that the client raises to its family's scale, a creature under one of the three scale auras, tauren, and a Generic server.

## 2026-12-22 — Keep each packet family on one client connection: 47 world packets move from the realm connection to the instance connection (follow-up to #604)

**Issue:** A 1.12 server sends one ordered stream. The proxy splits it over the client's two connections by each packet class's `ConnectionType`, and a class that names none gets the realm connection. The client does not order one connection against the other, so a realm packet sent next to an instance packet of the same family can change places with it. That produced the looping cast (#394, `SMSG_SPELL_PREPARE`) and the disconnect after a fear (#604, `SMSG_CONTROL_UPDATE`). A full table of every client-bound packet (ours, the native assignment, two other proxies) showed 216 packets on the realm connection, all by that default, and several families split across both connections: loot (the window and its slots on instance, the release, the money and the rolls on realm), melee (attack start, stop and hits on instance, the swing error, the combat cancel and the kill line on realm), cast visuals (a kit's cancel on instance, its start on realm), and item results next to the item's own update. 14 of them are on the instance connection in the native assignment. None of these has a report behind it; this is prevention for the kind of bug the two above were.

**Change:** 47 packet classes in `World/Server/Packets/` now pass `ConnectionType.Instance`, one line each, no default changed. A family moves whole or not at all.
- Native has them on instance (15): `SMSG_LOOT_RELEASE`, `SMSG_LOOT_MONEY_NOTIFY`, `SMSG_LOOT_ALL_PASSED`, `SMSG_LOOT_START_ROLL` (natively named `SMSG_START_LOOT_ROLL`), `SMSG_LOOT_ROLL`, `SMSG_LOOT_ROLL_WON`, `SMSG_LOOT_ROLLS_COMPLETE`, `SMSG_MOVE_SET_COLLISION_HEIGHT`, `SMSG_MOVE_UPDATE_KNOCK_BACK`, `SMSG_ENCHANTMENT_LOG`, `SMSG_INSPECT_RESULT`, `SMSG_RESPEC_WIPE_CONFIRM`, `SMSG_THREAT_UPDATE`, `SMSG_HIGHEST_THREAT_UPDATE`, `SMSG_THREAT_REMOVE`.
- Threat: `SMSG_THREAT_CLEAR`, so the proxy's own clear, update and remove stay in the order it sends them.
- Loot: `SMSG_COIN_REMOVED`.
- Melee: `SMSG_ATTACK_SWING_ERROR`, `SMSG_CANCEL_COMBAT`, `SMSG_PARTY_KILL_LOG`.
- Cast visuals: `SMSG_PLAY_SPELL_VISUAL_KIT`, `SMSG_CANCEL_AUTO_REPEAT`, `SMSG_TOTEM_CREATED`.
- Combat log: `SMSG_FEIGN_DEATH_RESISTED`, `SMSG_PROC_RESIST`, `SMSG_ENVIRONMENTAL_DAMAGE_LOG`.
- Items: `SMSG_ITEM_PUSH_RESULT`, `SMSG_INVENTORY_CHANGE_FAILURE`, `SMSG_ITEM_COOLDOWN`, `SMSG_ITEM_TIME_UPDATE`, `SMSG_BUY_SUCCEEDED`, `SMSG_BUY_FAILED`, `SMSG_SELL_RESPONSE`, `SMSG_READ_ITEM_RESULT_OK`, `SMSG_READ_ITEM_RESULT_FAILED`, `SMSG_DURABILITY_DAMAGE_DEATH`.
- Taxi: `SMSG_ACTIVATE_TAXI_REPLY`, `SMSG_SHOW_TAXI_NODES`, `SMSG_TAXI_NODE_STATUS`, `SMSG_NEW_TAXI_PATH`.
- Others, each joining a family already on instance: `SMSG_DUEL_COUNTDOWN`, `SMSG_GAME_OBJECT_DESPAWN`, `SMSG_GAME_OBJECT_RESET_STATE`, `SMSG_PET_ACTION_SOUND`, `SMSG_STAND_STATE_UPDATE`, `SMSG_POWER_UPDATE`, `SMSG_TRAINER_BUY_FAILED`. The dismiss sound packet that is new in this beta (`SMSG_PET_DISMISS_SOUND`) is declared on instance as well, with its sibling.
- Staying on the realm connection on purpose: sign-in, character select, the connection handshake, the world transfer and logout packets, and chat, guild, group, mail, auction, petitions and the quest-giver windows.
- Two replies the proxy builds itself are sent on the connection the client's request came in on, whatever the packet declares: the keyring bounce (`SMSG_INVENTORY_CHANGE_FAILURE`, `World/Server/PacketHandlers/ItemHandler.cs`) and the instant gold line (`SMSG_LOOT_MONEY_NOTIFY`, `LootHandler.cs`). Unchanged here.

**Verification:** `WorldPacketFamilyConnectionTests` (13): each family above travels one connection, next to members that were already on instance. All 13 fail before the change. `PacketConnectionTableTests` (4): a table of every packet class (340) with the connection each must use. A packet class that is not listed fails the test, so the default can no longer choose for a new packet; a class that uses another connection than its row fails it too. In game, Kronos PTR, 2026-12-22, one sitting on this change together with the control update's move: login, five loots, six kills, sit and stand, three fears, one flight, two map changes, logout. 14 of the 47 were sent in it and each reached the client in the order the proxy emits them; nothing wrong was seen. The other 33 were not sent in that sitting.

## 2026-12-28 — Release workflow: a version with a suffix builds

**Issue:** `Release.yml` passed the release's version to four build properties, `AssemblyVersion` and `FileVersion` among them. Those two take numbers only. With a suffixed tag such as `v5.2.4-hotfix.1` the compile stops with `error CS7034: The specified version string '5.2.4-hotfix.1' does not conform to the required format - major[.minor[.build[.revision]]]`, so the workflow could not build a hotfix or a beta release, and could not attach the archive or `JimsProxy-QuickStart.zip` to it. It had not shown because every run so far was for a plain version (5.2.1 to 5.2.5). It was found on 2026-12-28 while a hotfix release was being prepared: that release would have been published without its download files.

**Change:** `.github/workflows/Release.yml`: `AssemblyVersion` and `FileVersion` get the part of the version before the first dash (`5.2.4` for `5.2.4-hotfix.1`). `Version` and `InformationalVersion` keep the full version. For a plain version the command is the same as before. Build tooling only: the proxy's code and behaviour are unchanged, on every server type.

**Verification:** The workflow's publish command, run on a Windows machine against the 5.2.4 hotfix tree: with the old arguments and `5.2.4-hotfix.1` it stops with CS7034; with the new arguments it builds, and the executable carries product version `5.2.4-hotfix.1` and file version `5.2.4`. The workflow itself runs only for a real release, so its first run with a suffixed version is still to come.

## 2026-12-22 — Disconnect after a fear that also raises run speed: send the control update on the instance connection (#604)

**Issue:** Reported on Kronos: a disconnect shortly after a fear that also raises run speed (Pesterhide Snarler's Intimidating Growl, run speed +100%), often but not on every fear. When it happened the character kept the fear's speed after control returned and was disconnected about 2.5 s later, once it moved. A 1.12 server ends such a fear with the control update first and its forced run-speed restore second, as one ordered stream. The proxy sent `SMSG_CONTROL_UPDATE` on the realm connection (the packet class declared no connection, so it took the default) and the speed packets on the instance connection: two TCP connections, with nothing ordering one against the other. When the client handled the speed packets before the control update it kept the raised speed, while the server held the base speed. Captured on 5.2.5-beta.1 (15 fear ends, Kronos PTR): the control update, the proxy's regain-control re-send with the raised speed and the server's restore all leave in the same millisecond. On the test machine the client took the control update first all 15 times and ended on the right speed, so the bad order was not reproduced locally. This is the same class as the `SMSG_SPELL_PREPARE` split fixed for #394.

**Change:**
- `World/Server/Packets/MovementPackets.cs`: `ControlUpdate` declares `ConnectionType.Instance`. Every place the proxy sends a control update now shares one connection with the movement packets it is sent with, in the order the code emits them: the server's own control update with the speed changes after it, the taxi take-off (stop, control loss, stop, control loss, flight spline), the taxi landing restore (control, gravity, can-fly, unroot), and a teleport during a flight.
- This is a deliberate deviation from the native assignment (a native server sends this packet on the realm connection and does not rely on the order). On the instance connection the packet also passes the gates its neighbours pass: it queues behind a held login, waits with them while the instance connection is re-made on a transfer, and is dropped with them at character select.

**Verification:** `ControlUpdateConnectionTests` (5): the control update travels the instance connection; it shares the connection of the forced, spline and broadcast speed packets, the gravity, can-fly and unroot flags and the teleport; through the real handlers, a fear end (control update, then the speed changes), the taxi landing restore and the taxi take-off all leave on one connection in order. All 5 fail before the change. Full suite: 1622 passed. In game, Kronos PTR, 2026-12-22, on a build that also carried the follow-up change to other world packets: three Intimidating Growl fears ended on the normal run speed, with the two speed changes acknowledged in the order they were sent; one flight took off and landed in the emitted order; two map changes, login and logout; no disconnect. Not shown: the disconnect going away, since it was never reproduced (15 of 15 fear ends were clean on the test machine before the change). Mind Control was not exercised.

## 2026-12-22 — The Alterac Valley battle standards show a banner instead of a checkered cube

**Issue:** Reported by a 1.14 player with a screenshot: a Frostwolf Battle Standard placed in Alterac Valley was drawn as a small blue and white checkered cube. Reproduced on Kronos PTR with 5.2.5-beta.1: the server creates the standard (creature 14751) with display 14782. vmangos has the same display for it, and 14783 for the Stormpike Battle Standard (creature 14752). The 1.14.2 client has a row for each display, but the model files those rows name (`creature/spells/battlestandard_frostwolf_a_01.m2` and `battlestandard_stormpike_a_01.m2`) are not in the 1.14.2 build, nor in the other Classic Era builds checked (1.13.2 to 1.15.9), so the client draws its missing-model cube. Wowhead's Classic database shows the two standards with the displays of the generic Horde and Alliance Battle Standard (14542 and 14541), and the client has those models.

**Change:**
- `CSV/Hotfix/CreatureDisplayInfo1.csv`: two rows. Display 14782 gets the model of 14542 and display 14783 the model of 14541. Each row is the client's own row for the generic standard with the ID changed, so the 1.14 client draws the Alterac Valley standards with the banner Classic uses for them. No packet code is touched.

**Verification:** `BattleStandardDisplayTests` (2): each Alterac Valley display resolves to the same client model as its generic standard. Both fail without the rows. In game on Kronos PTR with the 1.14 client: a cube before, a Horde banner after, with the same display (14782) arriving from the server both times. The Stormpike standard was not checked in game. Every creature and game object display in the vmangos world database (1.12 rows) was checked against the file list of the 1.14.2 build, and no other display has a missing model file.

## 2026-12-21 — The healing value counts the enchants on your gear (#580)

**Issue:** Reported by a player on Kronos: with a healing enchant on the weapon, the healing value the 1.14 client shows (read through a character stats addon) did not include the enchant, while the 1.12 client counts it. A 1.12 server has no field for the healing value, so the proxy works it out from the player's gear and auras. It counted each item's own equip effects, the visible auras and the set bonuses (#571), but not the enchants on the items: the server applies an enchant as a passive aura with no visible slot, and no item template lists it.

**Change:**
- `CSV/ItemEnchantSpells1.csv` (new): enchant id to the spells that enchant applies while the item is worn, from the 1.12.1 client's SpellItemEnchantment data (1,390 rows, 1,325 enchants).
- `World/GameData.cs`: the table is loaded (`LoadItemEnchantSpells`), and `ComputeEquipmentSpellStats` adds the healing and spell damage effects of the enchants on the equipped items. A spell that also shows as an aura is counted once.
- `GlobalSessionData.cs` (`GetEquippedItemEnchantIds`): the permanent and the temporary enchant of each equipped item come from the player's visible item fields, and the enchants behind a random property ("of Healing") from the item object's remaining enchantment slots.
- So besides the weapon enchant of the report this also counts armour enchants, oils and stones, and random properties. The weapon spell power enchant adds its 30 to healing as well, as its 1.12 tooltip says. Spell damage per school is still only filled where the server sent no value.
- Both protocols: it is the proxy's own computation from 1.12 fields.

**Verification:** `EquippedEnchantStatsTests` (8): the weapon healing enchant is counted; several enchants add up; the spell power enchant counts for healing and every magic school (these three fail without the change); a spell that is also a visible aura is counted once; no enchants changes nothing; an unknown enchant adds nothing; the enchant ids are read from the visible item fields and the item objects; the shipped table has the known rows. Field, 2026-12-21, Kronos: with a mana oil on the weapon, the healing value in a character stats addon includes it.

## 2026-12-21 — The character screen remembers the order you drag your characters into

**Issue:** On the 1.14 character screen a player can drag characters into another order, and the client sends the new positions with CMSG_REORDER_CHARACTERS. A 1.12 server has no such request and the proxy had no handler for it, so the order was the server's again at the next login. Seen in game, and the client's request shows as untranslated 7 times in 4 archived logs. Both other HermesProxy lines keep the order in the proxy.

**Change:**
- `World/Server/Packets/CharacterPackets.cs`: `ReorderCharacters`, the client's request (a 9-bit count, then a GUID and a position for each character).
- `World/Server/PacketHandlers/CharacterHandler.cs`: a handler that saves the positions. Nothing is sent to the server.
- `World/Server/AccountDataManager.cs`: the positions are kept in `AccountData/<account>/<realm>/character-order.txt`, one line per character. A later drag is laid over what is saved, because the client may send only the characters that moved. When the character list is sent, saved positions are stamped on it, and a character that is no longer on the list is dropped from the file, so a deleted character's place is not kept for whoever gets its id next. A character made after the order was set has no place yet and goes after the saved ones. A problem with the file is logged (`charlist.order.failed`, always on) and never stops the list. A drag itself is logged only with Debug Output on (`charlist.order.saved`).
- `World/Client/PacketHandlers/CharacterHandler.cs`: the character list is stamped on its way to the client.
- Both protocols: the order is stored by the proxy, per account and realm.

**Verification:** `CharacterListOrderTests` (9): the request is read as GUIDs and positions; saved positions are stamped; a character no longer listed is dropped; one made after the order was set goes after the saved ones; a drag and a second partial drag through the real file come back on the next list; nothing saved leaves the list alone and writes no file; a damaged file is read as far as it makes sense; another realm has its own order; and through the real character list handler the list reaches the client with the saved positions (that case fails without the change). Field, 2026-12-21, Kronos: the order survived a full restart of the client. The captured request carried every character (nine) with the places 10, 20, ... 90. Reported by the maintainer on 2026-12-28 as confirmed in game: the order holds across a restart, and a character made after the order was set shows last.

## 2026-12-21 — Inspect shows a weapon's temporary enchant; a dismissed demon makes its sound

**Issue:** Two small things a 1.12 client has and the 1.14 client did not get through the proxy. (1) The inspect window is built from the other player's visible item fields. The item, its random property and the permanent enchant were passed on; the temporary enchant (a poison, an oil, a sharpening stone), the visible item's third field, was not. (2) When the owner dismisses a summoned demon the server sends SMSG_PET_DISMISS_SOUND with the demon's model id and position. There was no handler, so no sound played. Neither has been reported.

**Change:**
- `World/Client/PacketHandlers/CharacterHandler.cs` (`HandleInspectResult`): the temporary enchant goes in as enchant 1, beside the permanent one at 0, as both other HermesProxy lines do.
- `World/Client/PacketHandlers/PetHandler.cs`, `World/Server/Packets/PetPackets.cs`: a handler for SMSG_PET_DISMISS_SOUND. The 1.14 packet takes a creature display id, so the model is mapped to a display of that model for the imp, voidwalker, succubus and doomguard (table as in vmangos/HermesProxy c1255491); any other model is left alone as before. The packet goes on the instance connection with the pet's other packets (natively it is on realm; see the packet family entry of 2026-12-22).
- Both protocols: an ordinary 1.12 field, and a 1.12 packet translated whenever a server sends it. vmangos sends the dismiss sound by its source, to everyone near the pet and only for a model that has such a sound (model 11 for the warlock's imp); whether Kronos does is not known. With Debug Output on, the handler logs the model it got and the display it sent (`pet.dismiss_sound`).

**Verification:** `InspectTemporaryEnchantTests` (3), through the real update and inspect handlers: a weapon with both enchants is inspected with both, one with only a temporary enchant with that one (these two fail without the change), one with only a permanent enchant as before. `PetDismissSoundTests` (7), through the real handler: each of the five model ids gives its display id and the position; an unknown model sends nothing; the 1.14 packet is the display id, then the position. Field, 2026-12-21, Kronos: a sharpening stone and a mana oil both show on an inspected weapon. The dismiss sound was not tried, and no dismiss sound packet arrived in that session.

## 2026-12-21 — Pass the melee attack power multiplier on to the client

**Issue:** A 1.12 server sends the character's owner `UNIT_FIELD_ATTACK_POWER_MULTIPLIER`, the percentage effect on melee attack power (the orc racial Blood Fury is one). The writer for the 1.14 client sends that field when it is set, but the proxy never read it, so the client's copy stayed at its default. The ranged multiplier and the other attack power fields were read. Both other HermesProxy lines read it. The server works out damage itself, so only what the client displays could be affected; whether the 1.14 character sheet shows a difference has not been looked at. Nobody has reported it.

**Change:** `World/Client/PacketHandlers/UpdateHandler.cs`: read `UNIT_FIELD_ATTACK_POWER_MULTIPLIER` into `UnitData.AttackPowerMultiplier`, beside the ranged one. Both protocols: it is an ordinary 1.12 unit field.

**Verification:** `AttackPowerMultiplierTests` (3), through the real update handler: the melee multiplier is passed on, and the melee and ranged multipliers each go to their own field (both fail without the read); a create without the field sends nothing for it. Field, 2026-12-21, Kronos: an orc's attack power during Blood Fury reads correctly in a character stats addon on the 1.14 client.

## 2026-12-21 — Two proxy-internal fixes: the last-played character file, and a clock that followed the PC's date and time

**Issue:** (1) The proxy saves the last character played as `realm,name,guid,lastLogin` and read it back with the last two fields swapped, so its answer to the client's "last character played" request at login carried the login time as the character's id and the id as the time. The realm and the name were read correctly, which is why the client still went straight to the right realm. No visible effect is known. A file that did not parse threw inside that login request. (2) `Time.GetMSTime()`, the "milliseconds since start" stamped into spell packets as the cast time and used for auto shot timing and for the window that drops a duplicate failure packet, was the difference of two readings of the PC's date and time. A step of that clock during a session (a time sync, a manual change) shifted every later value. Nobody has reported either.

**Change:**
- `World/Server/AccountDataManager.cs`: `ParseLastSelectedCharacter` reads the fields in the order they are written and returns no entry for anything unreadable; an empty file (the state after the entry is invalidated) no longer logs an error.
- `Framework/Util/Time.cs`: `GetMSTime()` counts on the system's steady tick (`Environment.TickCount64` from `ApplicationStartTickCount`). The value means what it did: milliseconds since the proxy started.
- Neither depends on the server: both are the proxy's own bookkeeping, the same under Kronos and Generic.

**Verification:** `LastSelectedCharacterFileTests` (8): the fields are read in the written order; a save through the real file reads back what was saved (both fail with the old order); six unreadable forms give no entry. `SteadyClockTests` (1) pins the source of the count; a test cannot step the PC's clock. Not checked in game: nothing here is visible to a player as far as is known.

## 2026-12-21 — Packet logging also records the server side

**Issue:** With `PacketsLog` on, the proxy wrote only the packets it exchanges with the game client (`PacketsLog/modern_*.pkt`). What the 1.12 server sent, and what the proxy sent it, was not recorded, so "what did the server put in that byte" could not be answered from a session once the proxy had dropped or rewritten the byte. And when a server packet made a handler fail, the log named the opcode but the bytes were gone.

**Change:**
- `World/SniffFile.cs`: `WriteServerSidePacket` writes a record of the proxy and server leg in the same container as the client-side file, so the same tools read both.
- `World/Client/WorldClient.cs`: with `PacketsLog` on, every packet received from the server (before it is handled) and every packet sent to it (once it is on the wire) goes to `PacketsLog/legacy_<server build>_<time>.pkt` (`LogServerSidePacket`). It is the same setting as the client-side file; there is no new one. A capture problem never ends a session: the first failure is logged once (`packetlog.server_side.failed`) and capture stops for that connection.
- A server packet whose handler throws is also saved alone as `PacketsLog/legacy_error_<server build>_<time>.pkt`, whatever the setting, at most 20 per run (`SaveFailedServerPacket`, event `packetlog.failed_packet.saved`).
- `GlobalSessionData.cs`, `World/Server/WorldSocket.cs`: the server-side file is closed where the client-side one is.
- `HermesProxy.config`, `docs/configuration.md`, `docs/MANUAL-INSTALL.md`: the two files, that packet logging is not meant for regular play, and that the account name is not kept: the login packet carries it, and its bytes are blanked in the record (`BlankLoginAccountName`), while the packet on the wire is untouched. The password is never in that packet.
- With logging off a send to the server costs nothing extra: the record's copy of the packet is made only when the log is on (`LogPacketSentToServer`, which cannot throw into the send path).
- The three events `packetlog.server_side.failed`, `packetlog.failed_packet.saved` and `packetlog.failed_packet.save_failed` are always on. Each fires only on a failure.
- Both protocols. Nothing sent to the client or to the server changes.

**Verification:** `ServerSidePacketLogTests` (7): the record layout; a write after the file is closed is dropped; with logging off a send creates no file; with logging on a send through the real send path is recorded with its opcode and body; a failed packet is saved alone and the count for the run is capped; the account name in a login packet is blanked and nothing else; through the real send path the server receives the login packet with its name and the record holds it without (this one fails with the blanking removed). Field, 2026-12-21, Stonetavern, two sessions: both server-side files read end to end (1,435 and 1,032 records, both directions), and were 10 to 15 percent of the size of the client-side files.

## 2026-12-28 — Ready check: the same end-of-check lines for the whole raid, "not ready" apart from no answer (JimsPlus 1.2.9)

**Issue:** Feedback from a raid leader on the ready check work (#586, #588): the raid and the leader did not read the same result. When a check ends, the 1.14 client prints one line for the leader and the assistants, "The following players are AFK: ...", and it names everyone who is not ready, so a player who clicked No (at the keyboard, needs a moment) stands in the same list as one who never answered. A plain member is told nothing in chat and has only the raid frames, where both end as the same icon. In his raid several players looked away to the others when most of them had answered. The line is the client's own, so it reads the same on Kronos and on Generic servers.

**Change:** `Addons/JimsPlus/ReadyCheck.lua` (JimsPlus 1.2.9), always on, no setting. When a check ends, every 1.14 player who holds the answers reads the same three groups, each as a chat line of its own:

```
Ready: 36
Not Ready: Ironbeard, Stonehelm
AFK: Frostbeard, Thunderaxe
```

- Leader and assistants: a system chat filter takes the client's "The following players are AFK" line out of chat and the addon prints the groups in its place, once, when the check's end event has come as well (whichever of the two is handled second prints). "Everyone is Ready" and the "%s is not ready" lines are the client's own and stay.
- A plain member: the client prints nothing, so the addon prints the groups, or "Everyone is Ready" when that is the case. The answers are the ones the leader's proxy already shares with the raid (#588), so nothing new is sent. They are printed only when the member holds them: an answer about another player arrived while the check ran, or the check ended before its time was up (the leader's proxy said everyone had answered). With a leader who does not share, or one on a 1.12 client, a member's addon knows nothing about the others and prints nothing.
- The lines go to every chat window that shows system messages, in their color. They are separate messages because a chat window indents every line of one message after its first.
- A group with nobody in it is left out. Offline members aren't counted, as in the raid chat line, which reads as before (`Tally` feeds all three). When the addon did not see the check start (a /reload during it), the client's line stays.
- `Options.lua`: the tooltip of "Share ready check answers with the raid" says what the others now get from it. No JimsPlus tooltip carries a line break inside a paragraph any more (all pages; paragraph breaks stay, the wording is unchanged): the game wraps the tooltip on its own, and the two together left single words on a line.

No proxy change. A 1.12 player in the raid still sees a result only when the leader turns on "Post ready check results in raid chat".

**Verification:** The file run under a Lua VM with the game API stubbed (50 checks). Leader and assistant: the client's line is taken out and the three groups are printed as three messages, in each chat window that shows system messages and in no other, in the system color, once, also when the line is handled once per window or comes again; "not ready" only and AFK only each leave the empty group out; an offline member is not listed; with no check seen the client's line stays with its arguments; other system lines are left alone; a second check uses only its own answers; the raid chat line is unchanged; the groups are printed whether the client's line is handled before or after the check's end event; a line format with pattern characters in it; the starter's name with a realm suffix; nothing is added when the client says everyone is ready. Member: the three groups; a second end prints nothing more; "Everyone is Ready" when everyone is, the count when a member is offline; nothing with a leader who does not share (the player's own answer, then every member marked ready after the time is up); two players, where the only sign of sharing is the early end; nothing when the start was not seen; a client line that shows up as well is taken out and nothing is printed twice. No printed message holds a line break. With beta's file 27 of the 50 fail. Each "nothing is printed" check was shown to fail with its guard removed. Lua 5.1 syntax check clean on both files. In game (two 1.14 characters): the first build was reported working, with the second line indented and the Ready Check tooltips breaking oddly; the build with both changed was reported good, and so was the one after it with the other pages' tooltips reflowed. Not covered in game: a third character, so a member reading another player's answer in its own lines.

## 2026-12-22 — Nameplate distance for every character (#584)

**Issue:** The launcher's Nameplates option raises the game's 20 yard nameplate limit, but the distance itself is the game setting `nameplateMaxDistance`. The 1.14 client keeps that setting per character and does not accept it from a macro or the chat line. A line in Config.wtf reaches only the first character of a game launch: the game saves the value on that character and removes the line. A character switched to later in the session, or logged in on a launch without the line, stays at 20 yards. The observations of 2026-12-05 and 2026-12-06 are in #584.

**Change:**
- `Configuration/Settings.cs`, `HermesProxy.config`, `docs/configuration.md`: new key `NameplateMaxDistance`, an integer, default `0` (off).
- `World/Server/PerCharacterConfigCache.cs` (new): the per-character settings the proxy stores for a character are zlib text with one `SET name "value"` per line. `ApplyNameplateMaxDistance` puts `SET nameplateMaxDistance "<N>"` into them: an existing line gets the new value, otherwise the line is added at the end in the text's own line ending. The result is saved with a time newer than the stored one. Every other byte is kept.
- `World/Server/WorldSocket.cs` (`SendAccountDataTimes`): with the key above 0 this runs for the character logging in, before the times are reported to the client. The newer time is what makes the client ask for the settings again.
- A character the proxy holds no settings for. The client asks for a type whenever the reported time is not the one it has on record, and puts the served copy in place of its own file. So the proxy does not report a time for settings it would have to make up:
  - a character the server's character list marks as never having entered the world gets settings holding only this line, and has the value from its first login. It has no settings on the client. `World/Client/PacketHandlers/CharacterHandler.cs` keeps that mark on the account's character entry (`OwnCharacterInfo.FirstLogin`, `GlobalSessionData.cs`);
  - any other character is left alone at login. The client keeps its own file, sends it when it leaves the world, and the line is added at the next login. This keeps settings that were just imported;
  - if the client asks for the settings anyway (it has a time on record), it is sent settings holding the line instead of the empty copy it was sent until now (`HandleRequestAccountData`, `World/Server/PacketHandlers/ClientConfigHandler.cs`).
- Left alone: settings that already hold the line with that value (no rewrite and the same time, so nothing is fetched again at later logins), and stored settings that cannot be read (logged as `accountdata.per_character_config.unreadable`).
- The proxy never writes the line with 0: with the key at 0 or below nothing is touched.

**Server scope:** both. Nothing goes to the server; the change is between the proxy and the 1.14 client. With the key at 0 or absent nothing changes.

**Verification:** `NameplateMaxDistanceTests` (32 cases): the line is added, replaced, or left alone; a value that only starts the same is replaced; names match without regard to case; a longer name is another setting; the text's line ending is kept; the stored copy is rewritten on disk with a time that is never the stored one, also when the stored time is ahead of the proxy's clock; with nothing stored an older character is left alone, a character that never entered the world gets settings with only the line, and a request from the client is answered with the line; stored settings are never replaced by the one-line form; key 0 creates and changes nothing; unreadable data and the character's other account data are untouched; bytes above 127 in other lines survive; the real character list handler keeps the first-login byte. Each rule was removed once to see its cases fail: the save (4), the time rule (1), leaving an older character alone (1), the new-character rule (1), the answer to a request (1), the first-login mark (1).

Field, 2026-12-22, on a test build of this change with the client side captured and the launcher's Nameplates option on:
- Two characters that had been played before: at login a new time was reported for their per-character settings, the client asked for them and was served its own settings with the line added (14 and 15 lines). Both showed 41 yards. The second was logged in after the first without restarting the game, the case that showed 20 before.
- A character created in that session: served settings holding only the line at its first login, and showed 41. When it left the world the client sent its settings back with the line in them.
- With the Nameplates option off, so the game's own 20 yard limit: the same character showed 20, nothing was fetched, and the client's next save came back without the line.

## 2026-12-21 — The "immune" combat log line says when it was a periodic tick, on vmangos

**Issue:** When an effect meets an immune target the server sends SMSG_SPELLORDAMAGE_IMMUNE: caster, target, spell and one more byte. vmangos writes `isPeriodic` in that byte since 5793125fc (2026-12-13). It sends this packet from two kinds of place only: a periodic effect ticking on an immune target (true) and a damage shield meeting an immune attacker (false). So on a vmangos realm most of these packets are periodic ones. The 1.14 packet has a periodic flag for the same purpose, so the combat log (and addons that read it) can tell the two apart. The proxy read the first three values and always sent "not periodic". Nobody has reported it, and nothing changes on screen.

**Change:** `World/Client/PacketHandlers/SpellHandler.cs` (`ParseSpellOrDamageImmune`): under ServerType Generic the last byte is passed on as the 1.14 periodic flag. Under Kronos the flag stays off as before, because what Kronos puts in that byte is not known: the packet's translation was written from client-side captures. With `DebugOutput` on, the byte is logged on both server types (`combatlog.immune.trailing_byte`), so a Kronos session can show its value. A packet without the byte is still read. Generic servers only.

**Verification:** `CombatLogPacketTests`, 6 cases for this packet: under Generic the flag follows the byte (the byte-1 case fails with the old behaviour); under Kronos it stays off for either value; a packet without the byte is not periodic; the 1.14 packet writes the flag. Field, 2026-12-28, Stonetavern's test realm: three ticks of a damage-over-time spell on a banished creature arrived as this packet, 3 s apart, each with the byte 0. That realm's build is older than the vmangos change, so the flag stays off there until it updates.

## 2026-12-21 — A direction key pressed in the air reaches a vmangos server with its direction

**Issue:** When a 1.14 player presses a direction key in mid-air (a strafe during a running jump, forward while falling), the client sends the start packet with the direction only marked as pending and applies it on landing. 1.12 movement flags have no pending bits, so the server received, for example, MSG_MOVE_START_STRAFE_RIGHT without STRAFE_RIGHT. A 1.12 client never sends that; it reports the direction at once. vmangos's movement anticheat takes a start without its own flag for a cheat (`MovementAnticheat::CheckMoveStart`, BadMoveStart: threshold 1, kick, on the default settings once the anticheat is switched on). Not reported on this proxy. Reported to and reproduced by another HermesProxy fork on vmangos with the anticheat on, which fixed it this way. In our captures 1.7% of the starts a 1.14 client sent a Kronos server (2,009 of 118,542) had this shape, every one in the air with the matching pending flag set.

**Change:** `World/Objects/MovementInfo.cs` (`WriteMovementInfoLegacy`, `PendingDirectionsAsDirections`): under ServerType Generic, PendingForward, PendingBackward, PendingStrafeLeft and PendingStrafeRight go out as Forward, Backward, StrafeLeft and StrafeRight. The packet's type is not changed, so the start arrives as a start with its own flag. Generic servers only: Kronos accepts and relays today's packets, and what it gets is unchanged.

**Verification:** `MidAirDirectionKeyTests` (9): under Generic a start with only the pending strafe is written with the strafe flag, and each of the four pending directions as that direction (these five fail without the change); packets without a pending direction (the landing, a stop in the air) are byte-identical under both server types; under Kronos a pending direction is still left out. Field, 2026-12-21, both sides of the proxy captured. On a vmangos realm the client sent 9 start packets in the air, all with the direction only pending, and the server received all 9 with their own direction. On Kronos the one such packet went out without it, as before.

## 2026-12-21 — A character that has not logged in yet shows as level 1 on vmangos

**Issue:** Seen on a vmangos realm: a newly created character was listed as "Level 0" on the 1.14 character screen until its first login. Since vmangos a16dd8a5e (2026-11-14, "Player: List characters that never entered the world at level 0") the server sends level 0 for such a character; the 1.12 client shows that as level 1. The proxy passed the 0 on.

**Change:** `World/Client/PacketHandlers/CharacterHandler.cs` (`HandleEnumCharactersResult`, `CharacterListLevel`): under ServerType Generic a level of 0 on the character list becomes 1. The player cache and the account character list take their level from the same read, so they follow. The list's own first-login flag is unchanged. Generic servers only: Kronos sends the real level and keeps what it sends.

**Verification:** `CharacterListLevelTests` (5), through the real character list handler: under Generic 0 becomes 1 (this case fails without the change) and 1 and 60 are unchanged; under Kronos 0 and 60 are passed on as sent. Field, 2026-12-21, vmangos realm: the server listed a newly created character at level 0 and the character screen showed level 1.

## 2026-12-21 — Two Kronos-only behaviours no longer go to vmangos

**Issue:** Two things the proxy does for Kronos went to every 1.12 server, and a vmangos server's developer reported both as causing trouble there. (1) After a kill the proxy sends the server the attack stop that the 1.14 client, already told its attack ended, never sends itself (the fix for Kronos swinging on at the corpse, `PreemptAttackStopUpstream`). vmangos stops the killer's swing itself when the victim dies, and since vmangos 94a7aa4d9 (2026-11-14, "Combat: Answer every attack stop request") it answers a stop from a player with no victim with a stop that names no victim. The proxy takes only an answer naming the corpse as its own echo, so that one went down the normal stop path, cleared the pending-attack state and reached the client. By the code it could then cancel an attack the player has just started on the next target; nobody has captured that. (2) Every auction search ended with a `getAll` byte that only Kronos's parser reads. vmangos's reader stops at `usable` and writes an error line to the server log for the unread byte on each search.

**Change:**
- `World/Client/PacketHandlers/CombatHandler.cs` (`HandlePartyKillLog`): the stop for the server is sent only under ServerType Kronos. The stop for the client is unchanged on every server.
- `World/Server/PacketHandlers/AuctionHandler.cs`: the 1.12 search packet is built by `BuildAuctionSearch`, and the `getAll` byte is written only under ServerType Kronos (`SendsAuctionGetAllByte`).
- Generic servers only. Under Kronos both packets are what they were.

**Verification:** `KronosOnlyBehaviourTests` (5): through the real `SMSG_PARTY_KILL_LOG` handler a kill of the settled attack target sends one stop to the server under Kronos and none under Generic (that case fails with the old condition), and the client-side stop is armed in both; an empty-name auction search is 33 bytes under Kronos and 32 under Generic; the byte changes nothing before it. Field, 2026-12-21, both sides of the proxy captured. On a vmangos realm, 6 kills with an attack on the next target right after each: every attack started, the server received 10 attack stops, all of them sent by the client itself and none by the proxy, and there was no swing error for a dead target; two auction searches went out at 32 and 43 bytes and were answered. On Kronos, 3 kills, each followed by the proxy's stop as before, no swing error for a dead target. (Both captures hold the ordinary out-of-range and facing errors: 9 on the vmangos realm, 5 on Kronos.)

## 2026-12-21 — Ships and zeppelins: vmangos's current round-trip times (#582)

**Issue:** Reported by a player waiting at the Grom'gol tower on Stonetavern: the arriving zeppelin showed up in the wrong place in the distance, then snapped onto its route and flew in. vmangos does not send a transport's round-trip time, so the proxy fills GAMEOBJECT_LEVEL from `CSV/Transports1.csv` (`ObjectUpdate.InitializePlaceholders`), and the client takes the server's path timer modulo that value to place the transport. The table held vmangos's values of June 2021 (Naxxramas: April 2022). vmangos has changed them since: the Grom'gol to Undercity zeppelin on 2022-07-18 (335297 to 333044), and on 2025-05-30 seven other routes by 1 to 4 ms and Naxxramas by 81 ms. Its path timer is not reduced to one round trip, it runs on from server start, so an error of a few milliseconds is multiplied by the round trips made since then. Captured on 2026-12-21 with the server up 83 hours: by vmangos's current values the old table put the client's Grom'gol to Orgrimmar zeppelin 2.9 s behind the server's (982 round trips at 3 ms) and the Grom'gol to Undercity zeppelin 2.4 to 4.7 s behind.

**Change:** `HermesProxy/CSV/Transports1.csv`: the nine round-trip times are vmangos's current ones for a 1.12.1 server: `transports`.period as migration `20250530110153_world.sql` leaves the table. That migration keys the table by client build, and the rows that apply to build 5875 are these nine, Naxxramas included (1208095 to 1208014). Generic servers only: a server that sends GAMEOBJECT_LEVEL itself, as Kronos does, keeps its own value and the table is not used for it.

**Verification:** `TransportPeriodsTests` (9) pin the values in the shipped table; all nine fail on the old table. Field-verified on Stonetavern in back-to-back sessions with the old and the new table, both sides of the proxy captured: with the old table the arriving zeppelin was drawn in the wrong place first (for 2.85 s by the capture's numbers), with the new table it appears on its route. Not changed here: on 2026-12-05 the same server stamped a transport's arrival 58 to 120 ms before its route's leg change (on 2026-12-21, 1 to 98 ms after it). On such a day a flash of that length may remain.

## 2026-12-14 — Ready check: the leader's proxy shares the answers with the raid (#588); JimsPlus 1.2.8 Ready Check page

**Issue:** After #586 a 1.14 member's check ends cleanly, but the member still sees nobody else's answer while it runs and waits the full 30 s, because the server sends the answers to the raid leader only. Changing the server to send them to everyone is not an option: a 1.12 member's client treats every copy of the ready check message as a new check and opens the popup again. 2019 Classic showed every member each answer as it came in.

**Change:**
- `World/Client/ReadyCheckShare.cs` (new): the share messages, prefix `JPRC`: `A <legacy player guid, hex> <1 ready | 0 not ready>` and `E`.
- `World/Client/PacketHandlers/GroupHandler.cs`: on the leader, each answer the server forwards while the check runs is passed on as a hidden raid (or party) addon message, and `E` follows when everyone online has answered (`ShareReadyCheck`). At the deadline nothing is sent: a member that holds shared answers ends its own check the normal way at the same time. On a member, `TryHandleReadyCheckShare` turns a share from the current leader into the answer packet the raid frames draw, and `E` into the end of the check. A share is never shown as chat; one from anyone but the current leader, or outside a running check, is dropped. The leader's own share, which the server sends back to it, is dropped too.
- `World/Client/PacketHandlers/ChatHandler.cs` (vanilla `SMSG_CHAT`): the share is handled before the HealComm and addon-prefix paths.
- `World/Client/ReadyCheckTracker.cs`: shared answers count as real answers for the end (the normal end, not the quiet clear).
- Sharing follows JimsPlus "Share ready check answers with the raid" (on by default): `R SHARE 1|0` on the sideband (`World/Server/PacketHandlers/ChatHandler.cs`, `GlobalSessionData.ReadyCheckShare`). Showing shared answers is always on.
- JimsPlus 1.2.8 (`Addons/JimsPlus`): a "Ready Check" page (left tree, and a "Ready Check >" button on the main page) with "Post ready check results in raid chat" (leader, off by default: one raid line when the check ends, for example "Ready check: 37/40 ready. Not ready: Ironbeard. AFK: Frostbeard.", online members only, kept within 255 characters with "and N more") and "Share ready check answers with the raid". New file `ReadyCheck.lua`. Main page wording: one "(reload required)" tag on every setting that needs a reload, the pet bar lock marked "(this character)", the cast-bar tooltips state their defaults, and two chat confirmations now use their checkbox's name.

**Verification:** `ReadyCheckShareTests` (11): the messages round-trip and junk is refused; the leader shares each answer and the end when everyone has answered; nothing is shared with sharing off, outside a check, or by a player who isn't the leader; on a member a share from the leader draws the answer live (from a real 1.12 raid and party chat packet, with its NUL) and the shared end ends the check; shared answers make the deadline end the normal one; a share from someone else, outside a check, or the leader's own echo draws nothing, and none reaches the client as chat. With both share paths off 7 of them fail (the other 4 are the round trip and the three checks that nothing is shared). Full suite: 1584 passed. The Lua passes a 5.1 parse and a behaviour test of the raid line (defaults, leader only, the starter counted as ready, offline members left out, the 255-character cap) and of the sideband messages. In game (two 1.14 clients, Kronos PTR, one check on Kronos live, 2026-12-14) the two-client checks passed: the member's check ending right after the last answer instead of at 31 s, the raid line, the Share switch, an assistant's refused start followed by the leader's check with a popup, and the check on live starting once.

## 2026-12-14 — Ready check: end every check on the 1.14 side, start a Kronos leader's own check, 30 s as on 1.12 (#586)

**Issue:** Reported by a 1.14 player in raids: as a member, every ready check left a pending icon on each raid frame until /reload, and only the leader ever saw answers. A 1.12 server never ends a check and forwards each answer to the raid leader only (vmangos `HandleRaidReadyCheckOpcode`; Kronos does the same). The proxy ended the check on the 1.14 side only once every answer had arrived, which never happens on a member and, on a leader, never happens when someone ignores the popup (no answer is sent then). Two captures from October show the member side: the start, the player's own answer, then nothing. The answer count was reset only when it filled, so a check with a missing answer ended the next one early. On Kronos the empty start is never sent back to the player who asked for it (2026-12-13, Kronos PTR: 7 starts from a 1.14 leader, none came back, on the stock build and the fix build), so a 1.14 leader had no check of its own and drew none of the answers. The proxy also told the 1.14 client 35 s, while a 1.12 popup and a 1.12 leader's tally use 30 s, so a 1.14 answer given between 30 and 35 s reached a 1.12 leader after its summary.

**Change:**
- `World/Client/ReadyCheckTracker.cs` (new): one check's deadline, the members who answered, whether the player started it and whether the player's popup is still open. Shared by the server packet thread, the client socket thread and the deadline timer under one lock.
- `World/Client/PacketHandlers/GroupHandler.cs`, vanilla `MSG_RAID_READY_CHECK`: a start resets the check and gives the 1.14 client 30 s (`ReadyCheckTracker.LegacyDurationMs`); the starter is the player when its own client asked for this check, otherwise the leader. An answer ends the check once every online member other than the player has answered (offline members are not waited for). A timer per connection (`ArmReadyCheckTimer`, re-armed by each check, stopped in `WorldClient.Disconnect`) ends the check one second after its 30 s: on the leader the normal way (`SMSG_READY_CHECK_COMPLETED`, anyone who did not answer shows as not ready); on a player that received no answers by marking every member answered once the time is up, which clears the icons with no chat line, plus `SMSG_READY_CHECK_COMPLETED` when the player's own popup is still open, which closes it with "You were AFK for a ready check". The end packets skip the delayed-packet queue, which only the packet thread may touch.
- `BeginOwnReadyCheck` (1.12 servers, `ServerType` Kronos only): when the leader's own client starts a check, the proxy also starts it on that client, naming the leader as the starter. A start from anyone else is not remembered: Kronos ignores it, and the first build then named that assistant as the starter of the leader's next check (no popup for it). Generic servers send the start back to everyone and keep the old path.
- `World/Server/PacketHandlers/GroupHandler.cs`: the echo of the player's own answer carries the current party GUID instead of a fixed one; the player's own start and answer are passed to the tracker.

**Verification:** `ReadyCheckEndTests` (17): the start names the leader and gives 30 s; the player's own request names the player, once; a leader ends at once when every online member has answered, without waiting for an offline one; a missing answer ends the check the normal way at the deadline and not before; a missing answer does not end the next check early; a late answer ends nothing; a member that answered is cleared quietly (every member, itself included); a member whose popup is open is cleared and then ended; a member that started the check (Generic) is cleared quietly; the end happens once; leaving the group before the deadline sends nothing; on Kronos the leader's own start starts the check on its client and the answers end it, or the deadline does; on Kronos an assistant's refused start starts nothing and the leader's next check is still the leader's; every start arms the timer 31 s out; a timer that fires early waits out the rest; the timer after a disconnect sends nothing. With the old handler 9 of the first 11 fail; with the first build's Kronos behaviour the 3 Kronos tests fail; with the timer off the 2 timer tests fail. Full suite: 1573 passed. In game (Kronos PTR, two 1.14 clients, 2026-12-13): on the stock build and the first fix build the leader saw no check and no answers; with the Kronos start the leader's check started at the click and ended on the member's answer, and the member's icons cleared after the deadline (the timer replaced a first version that waited for the next server packet).

## 2026-12-14 — Name the mail in the item text query so current vmangos answers it (#581)

**Issue:** On Stonetavern a mailbox holding any mail with body text showed no mail at all (player report). Before 3.3 a mail's body is item text: the proxy asks for each text it has not cached with CMSG_ITEM_TEXT_QUERY and holds the mail list until every text has arrived (`HandleMailListResult`, `HandleQueryItemTextResponse`). It sent the query as text id, mail id, 0. vmangos bc76110 (2026-12-04, "Verify client has access to item texts queried") reads the last eight bytes as a GUID and answers only for a mail GUID (high part 0x7000, `HIGHGUID_MAIL`, counter = a mail of the player with that text id), an empty GUID, or an item the player holds. Otherwise it logs a cheat attempt and sends nothing. The proxy's GUID was none of those, so the list was never sent. Auction house invoice mails carry body text too, so a single one of those was enough.

**Change:** `World/Client/PacketHandlers/MailHandler.cs`: `BuildMailTextQuery` writes the text id and then the mail GUID, `0x7000 << 48 | mail id`, which vmangos's `HIGHGUID_MAIL` comment gives as the form the 1.12 client uses in this packet. Under ServerType Kronos the query keeps the bytes it has always had. Servers from before bc76110 ignore the field.

**Verification:** `MailTextQueryGuidTests` (3): under Generic the GUID has high part 0x7000 and the mail id in the low half, also for a mail id with the top bit set; under Kronos the 12 bytes equal the old query. The two Generic tests fail with the old bytes. Full suite: 1559 passed. Kronos PTR (2026-12-13, test build of this branch with #590's branch and #583): the auction mail texts were fetched and the mailbox listed them, so the unchanged Kronos path still works. Not yet checked in game on Stonetavern; the mail GUID was checked against the vmangos source (`WorldSession::HandleItemTextQuery`, `ObjectGuid::IsMail`, `ObjectGuid::GetCounter`).

## 2026-12-13 — Show the buyer and seller on auction house invoice mails (#589)

**Issue:** Reported by a player on the 1.14 client and confirmed on Kronos and on Stonetavern: a "sold" auction house mail showed no buyer and a "won" mail no seller. A 1.12 server writes the other player into the body of the invoice mail as the player's GUID low in hex, right-aligned to 16 characters with spaces, then the sums: `            eb10:84:84` for a won mail (seller, bid, buyout), and bid, buyout, deposit and cut for a sold one (vmangos `AuctionHouseMgr::SendAuctionWonMail` / `SendAuctionSuccessfulMail`; every won and sold mail in our Kronos captures has the same form). The proxy passed that text through unchanged. Modern clients get the player there in their own GUID text form, `Player-<realm>-<counter>`, as TrinityCore writes it (`AuctionHouseMgr::BuildAuctionWonMailBody` / `BuildAuctionSoldMailBody`).

**Change:** `World/Client/PacketHandlers/MailHandler.cs`: `AuctionInvoiceBodyForClient` rewrites the player field of won (1), sold (2) and sale pending (6) auction mails into `Player-<realm>-<counter>` with `ToClientGuidString()`, from the same GUID the proxy gives that player everywhere else. A GUID of 0 becomes the null GUID text. The sums, the other kinds of auction mail and every other mail are left as sent. The two places that sent the mail list (straight away, or once the last item text arrived) now share `SendMailList`. Applies to every server type.

**Verification:** `AuctionInvoiceBodyTests` (10), on bodies copied from Kronos captures: won and sold are rewritten with the sums intact, the text matches the proxy's GUID for that player, a GUID of 0 gives the null GUID text, and the kinds without an invoice, a player's letter, a body already rewritten (a held list sent again) and an unreadable record are left alone. The four rewrite tests fail with the rewrite turned off. Full suite: 1566 passed. Kronos PTR (2026-12-13, two characters, test build of this branch with #581's branch and #583): the sold mail names the buyer, with sale price 1s, deposit 0, cut 5c and amount received 95c; the won mail names the seller, with amount paid 1s. The won mail reached the client as `55:0:1` / `Player-1-0000000A:100:100`, the same GUID the client had already asked the name of at login.

## 2026-12-12 — Report the measured round trip in the keepalive ping (#418)

**Issue:** The proxy's keepalive CMSG_PING always reported a latency of 0. A native client reports its measured round trip there, and vmangos reads the field: `PointMovementGenerator` adds the target's latency to how far a Charge at a moving player leads it (when movement extrapolation for Charge is on), and `MovementAnticheat` adds it to the window after a rejected movement packet. So on vmangos a Charge at a moving proxied player led by 0 instead of that player's latency. The 1.14 client's own value can't be forwarded instead: it measures its pings against the proxy, which answers them locally, so it is close to 0. Found while working on #418.

**Change:** `GlobalSessionData.cs`: `RecordPongReceived` keeps the last raw round trip. It is recorded before the 300 ms outlier filter the spell timing uses, so a high-ping player reports the real value. `GetPingLatencyMs` returns it (0 until the first round trip, capped at 60 s), and it resets with the round trip smoothing. `World/Client/WorldClient.cs`: `SendKeepAlivePing` sends it. The ping schedule is unchanged: one ping when the world connection authenticates, then one every 30 s. The server's over-speed ping rule (pings less than 27 s apart) is therefore not affected. `World/Server/WorldSocket.cs`: the comment that called the value cosmetic is corrected.

**Verification:** `PingLatencyTests` (7): 0 before any round trip; the measured value reported as it is, high values included, absurd ones capped; a round trip above 300 ms, through the real ping and pong recording, is reported in the next ping while the spell timing still leaves it out. With the value recorded after the filter that last test fails. Full suite: 1563 passed. Field, Kronos, test build, seven sessions on 2026-12-10: the keepalives carried 156 to 172 ms, 30 s apart, with 0 packet errors and 0 unplanned disconnects. Charges at a running target landed the same with a reported latency of 0 and with the real value (5 against 9 charges), so no change is expected on Kronos today.

## 2026-12-05 — Translate the transport GUIDs vmangos sends since 2026-11-10 (0x6000, 0x8000); a create the proxy cannot place no longer ends the session

**Issue:** On 2026-12-04 every player on a vmangos realm (Stonetavern) was disconnected with WOW51900319 while entering the world. vmangos changed the high part of its transport GUIDs on 2026-11-10: 0x8000 for ships and zeppelins (was 0x1FC0, vmangos 6bb135c) and 0x6000 for elevators and trams (was 0xF120, vmangos 46be0e8). A third commit of that day marks the update packets that carry a transport (fe6bf62), a header byte the proxy reads and does not need. The proxy took the kind of a legacy object from the top 16 bits of its GUID with a fixed table. An unknown value gave the empty GUID, the `ObjectUpdate` built for an empty GUID has no game object section, and `StoreObjectUpdateInternal` failed on the first game object field of the create (NullReferenceException). The receive loop ended and the session dropped. vmangos sends the map's transports in the first object update after login, so this hit every login. Field log: four `guid.legacy.unknown` with 0x6000, then `packet.error` on SMSG_COMPRESSED_UPDATE_OBJECT. Kronos still sends 0xF120 and 0x1FC0.

**Change:** `World/Enums/ObjectType.cs`: `HighGuidTypeLegacy.TransportAlt` (0x6000) and `MOTransportAlt` (0x8000). `World/HighGuid.cs`: `HighGuidLegacy.TryResolve(high, serverType)` takes the two values for Transport and MOTransport under every `ServerType` except Kronos. Under Kronos they stay unknown, as before: Kronos logs carry junk unknown high parts of that shape (0x8A00, 0x6B01 and others), and the gate keeps an exact 0x8000 among them from ever becoming a transport. `World/WowGuid128.cs` and `World/WowGuid64.cs`: a transport with one of the two high parts carries its whole legacy GUID in the low half of the modern Transport GUID (that half is zero for transports with the older high parts, which keep their form), and `WowGuid64.Create` returns it unchanged. The client names its transport in every movement packet it sends while aboard and the server looks it up by the whole GUID, so rebuilding it from the modern GUID would send 0xF120 or 0x1FC0 back. `World/Client/PacketHandlers/UpdateHandler.cs`: `ReadCreateObjectBlock` returns false, and the create is read to its end and left out of the translated packet, when its GUID is empty or the update built for it has no section for the object type the server wrote (`ObjectUpdate.HasDataFor` in `World/Server/Packets/UpdatePackets.cs`). Before, that create threw and ended the session. One always-on event per session for each legacy high part and object type, `update.create.left_out`, with the whole legacy GUID. DebugOutput only: `guid.legacy.transport_kept_whole`, once per high part and game object type. `GlobalSessionData.cs`: the two sets behind those events. `docs/configuration.md` and the `ServerType` comment in `HermesProxy.config` say what `Generic` covers.

**Verification:** `LegacyTransportHighGuidTests` (13), through the real SMSG_UPDATE_OBJECT handler: a transport create with either GUID reaches the client as a Transport GUID that converts back to the same legacy GUID, with its entry and game object type; the two GUIDs differ from transports with the older high parts and the same entry and counter; transports with the older high parts translate exactly as before under both server types; under Kronos the two values stay unknown and such a create is left out; a create with an unknown kind of GUID, and one whose object type does not fit its GUID, are left out while the rest of the packet is translated. The seven cases that depend on the two mappings fail with them removed. On unmodified beta the left-out cases throw the NullReferenceException of the field log. Full suite: 1569 passed. Field, 2026-12-05, Stonetavern, a new character: login, an Undercity elevator, three zeppelin rides with a map change on the same continent and a crossing to Kalimdor, three logouts and logins aboard. 0 packet errors, 0 creates left out, 138 transport creates reached the client (0 before), the client named its transport in 161, 127 and 24 of its own packets, no disconnect. `guid.legacy.transport_kept_whole` showed 0x6000 on game object type 11 and 0x8000 on type 15. Field, same build, Kronos: logins, the Orgrimmar to Undercity zeppelin with logins aboard (one after the continent changed while logged out) and an Undercity elevator. 0 kept-whole events, every transport in the older form, 0 errors, 0 creates left out.

## 2026-11-18 — Free the next-melee slot when a charm ends the queued swing with SPELL_FAILURE alone (Heroic Strike / Maul dead until relog, #575)

**Issue:** Reported on Kronos by a bear tank (Maul "sometimes just doesn't work until I relog" in raids) and a warrior (Heroic Strike stops working after Lucifron's mind control). The proxy tracks the queued next-melee press (Heroic Strike, Cleave, Maul, Raptor Strike) in `CurrentClientNextMeleeCast`, and while it is set rejects every next-melee press itself with CAST_FAILED SpellInProgress on the client cast id. It was cleared only by the swing's SPELL_GO, by a failed CAST_RESULT for the same spell, or by a session reset. A charm that lands while the swing is queued (Flamewaker Protector Dominate Mind 20604, or a priest's Mind Control) makes Kronos end the swing with SMSG_SPELL_FAILURE and no CAST_RESULT, so the slot stayed set until a map change or a relog. Reporter capture: Maul queued, Dominate Mind and the SPELL_FAILURE at 13:10:15.484, no CAST_FAILED after it, then 684 Maul presses over 20 minutes rejected by the proxy. Other interrupts (fear, stun, target death, the player's own cancel, a form exit) send SPELL_FAILURE and CAST_FAILED and were never affected (854 of 854 next-melee failures in our captures).

**Change:** `GlobalSessionData.cs`: `ClientCastRequest.ServerFailureSeen`; `GameSessionData.MarkNextMeleeServerFailure` sets it on the slot's request when the local player's SPELL_FAILURE names the slot's spell, and `TryReleaseServerFailedNextMeleeSlot` frees a marked slot. `World/Client/PacketHandlers/SpellHandler.cs` (`HandleSpellFailure`, local caster): marks the slot. `World/Server/PacketHandlers/SpellHandler.cs` (`HandleCastSpell`): before the occupied-slot reject, a marked slot is released and the press is forwarded, with the ungated event `cast.next_melee.slot_released_after_spell_failure` (it fires only on this edge). The normal SPELL_FAILURE then CAST_FAILED pair is unchanged: the CAST_FAILED still resolves and clears the slot. The auto-repeat slot is untouched.

**Verification:** `NextMeleeSlotServerFailureTests` (7): a live slot is not released; a SPELL_FAILURE for the slot's spell marks it and the next press releases it; the mark alone does not clear the slot; a failure for another spell does not mark it; an empty slot is a no-op; the release is one-shot; the auto-repeat slot is untouched. The three tests that depend on the mark fail with the mark removed. `NextMeleeSlotServerFailureHandlerTests` (4) run the real handlers instead (the 1.12 SMSG_SPELL_FAILURE and SMSG_CAST_FAILED through the legacy packet table, the press through `HandleCastSpell`): after a lone SPELL_FAILURE the next press is forwarded to the server and owns the slot; the normal SPELL_FAILURE then CAST_FAILED pair still answers the press on the slot's server id with the real reason and frees the slot; a live slot still rejects the next press on its client id; another player's SPELL_FAILURE does not free ours. Each call site is pinned: with the mark removed, or the release removed, the first fails; with the mark moved out of the local-caster block, the last fails. `WorldSocket.ClientSendSpyForTest` (test seam, same convention as `WorldClient.ClientSendSpyForTest`) catches what `HandleCastSpell` sends the client. Full suite: 1475 passed. PTR (2026-11-18, two characters, a priest's Mind Control on a warrior with Heroic Strike queued): the stock build reproduced the wedge (every press "Another action is in progress", cleared by a teleport to another map, not by /reload or a same-map teleport). With the fix, in three Mind Control rounds the first Heroic Strike press after control returned was forwarded and swung, the release event fired three times and nowhere else, and normal play was unchanged (Heroic Strike pressed while Cleave is queued is still rejected as before).

## 2026-11-12 — Announced heals: in range the server's cast decides; out of range the spell is named only when certain, else "Unknown Heal"

**Issue:** Builds on the entry below, after measuring what it left open. Source: 20 packet captures (`PacketsLog/modern_*.pkt`, July to November, 45 healer-sessions) holding 10,726 heals announced by a group member's addon (HealComm-1.0 `Heal/<target>/<amount>/<castMs>/`). 10,579 (98.6%) came from a healer in range, the announcement a median 109 ms after the server's own SMSG_SPELL_START (99th percentile 406 ms; 2 arrived first). 147 came from a healer out of range (24 healers), and in the logged cases nothing but the announcement named that healer: no cast start, no SMSG_SPELL_GO, no heal log. Five defects in `World/HealCommBridge.cs`:
1. In range, the prediction LibHealComm-4.0 addons show ended only on the healer addon's own stop or on a timer set from the announced cast time. The server's cast finish or failure was not used. HealComm-1.0 sends no stop for a completed heal and pfUI spells its stop `HealStop`, which nothing matched (pfUI's own receiver included), so a cancelled heal's prediction could stay to the end of the cast it never finished. An announcement that arrived after the cast had already ended started a prediction for a heal that was over.
2. Out of range, the synthesized cast carried a fixed spell per class (Greater Heal, Healing Touch, Holy Light, Healing Wave), and Greater Heal when the class was not on record. Against 36,890 logged heal casts that names the right spell 22% of the time.
3. A visible player's class was read from UNIT_FIELD_BYTES_0 and not kept. The player cache learned a class only from a name query (also who, guild and arena rosters); the client asks for a name only when it does not hold it from an earlier login, and a group list carries no class. That is how a grouped shaman in view came to be cast as Greater Heal.
4. The end-of-cast timer was not moved by pushback (`Healdelay`). In one logged cast the prediction was removed 1.2 s before the heal landed.
5. A proxied healer's LibHealComm-4.0 message names the spell; the rewrite to HC-1.0 discarded it, so a proxied receiver had to guess the one fact the sender's side knew for certain.
6. In a battleground the stop the bridge sends LibHealComm-4.0 went out on a channel the library does not listen to there, so no heal it showed was ever ended by the bridge.

**Change:**
- `World/HealCommBridge.cs`, healer in range: `OnRealSpellEndFromOther` (called from `HandleSpellGo`, `HandleSpellFailedOther` and the observer branch of `HandleSpellFailure` in `World/Client/PacketHandlers/SpellHandler.cs`) ends the tracked heal when the server says that cast completed or failed, and sends LibHealComm-4.0 its stop then. The packet is matched to the heal by the cast id the proxy pairs it to (`TryPairObservedTerminatorCastId`, `TryPairObservedGoCastId`), not by caster and spell. A 1.12 failure names only those two, and the server sends the same packets as the late echo of an earlier cast of the same spell: 46 of 10,660 logged heal casts by other players (44 from one healer, about 80 ms into the next cast), which caster and spell alone would have ended for the whole cast. An instant used mid-cast ends nothing. `MatchRealCast` replaces `TryAdoptRealCast` and has a third answer: the client saw that cast start and end, so the announcement is dropped. A synthesized cast whose healer has since come into range is ended by that healer's heal completing, not by a failure (there is no cast id to pair it to). What remains: a second cast request refused while the first is still casting is reported with the same packets as an interrupt and does pair to the live cast. 26 of the 1,271 failures paired to a live heal were followed by the heal firing; 23 lost at most 270 ms of prediction just before the heal landed, and 3 (the failure in the first 250 ms of the cast) lost the rest of the cast. Not believing a failure that early or that late was measured and rejected: 42 real cancels fall in the first 250 ms and 208 in the last 300.
- Healer out of range: `IdentifyDirectHeal` names the spell only for a class and cast time at which one spell made up at least 99% of the logged casts (paladin 1500 Flash of Light and 2500 Holy Light; priest 1400 and 1500 Flash Heal; druid 2500, 3000 and 3500 Healing Touch; shaman 2000 and 3000 Healing Wave; the counts are in the method's comment). The announced cast time equals the server's in all 10,451 heals where both were logged. Everything else (priest 2500 and 3000, druid 1500 and 2000, shaman 1500 and 2500, any other cast time, a class not on record) is not named: it is cast as a stand-in, the priest spell named plain "Heal", and JimsPlus is told the spell is not known. The announced amount was tried as a third input and does not separate the ambiguous cases (the ranges overlap). 126 of the 147 logged out-of-range heals fall in a named cell; the stand-in covers the other 21 (0.2% of announced heals). What the 1.14.2 client does with the synthesized cast: it records the incoming-heal entry, and posts the combat log line, only when the caster's unit object exists, and on this setup it keeps no cast bar and fires no cast event for any unit but the player (the proxy reports expansion level 0 at login). For a healer with no unit on the client the synthesized cast therefore does nothing: that heal reaches LibHealComm-4.0 through the LHC40 message and JimsPlus through the sideband below, which is the only bar such a healer can have. The synthesized cast still does its job for a healer who is in view while the server sent no cast start. A hotfix-only spell named "Unknown Heal" (id 1999001, behind a setting) was built for the stand-in and taken out again before release: there is nowhere on the client it could have shown.
- The client's own incoming-heal number for a healer in range, off by default. Each player can turn it on in JimsPlus (main page, "Incoming Heals": the switch "Show incoming heals on the default Blizzard frames", off by default, and under it Raid frames, Party frames, Player frame and Target frame, on by default and greyed while the main switch is off; account-wide; `/jp heals` turns the main switch on or off); JimsPlus sends `H\tAMOUNT\t1` (the main switch and at least one frame switch on, and no HealComm library loaded on that client) or `0` over the sideband at every loading screen (`HandleHealCommSideband` in `World/Server/PacketHandlers/ChatHandler.cs`, `HealCommBridge.SetNativeAmountEnabled`). `HealCommNativeAmountInRange` (default false; `Configuration/Settings.cs`, `docs/configuration.md`) turns it on for every player on the proxy, whatever the checkbox says. `AttachNativeAmount` sends the server's cast start a second time with the announced amount in the heal-prediction block (same cast id, spell and visual; the time left as the cast time; the announced target). On the client the start runs again on the existing cast and records the prediction, and for another unit the only other effect is a second SPELL_CAST_START combat log line; the running visual is neither restarted nor stopped while the visual id is unchanged. JimsPlus is told first (`JP_HC:R:<caster>`) so its bar does not start over on that line; other combat-log-driven cast bars will. The client removes the entry only when it processes that cast's SMSG_SPELL_GO or failure, and a failure only while the caster's unit exists: not on the caster's next cast, not by time, not when the caster leaves view. The proxy forwards those two packets already. For the rest the bridge keeps every entry it creates (`_nativeAmounts`) and ends it with an SMSG_SPELL_FAILED_OTHER for that cast id: before the caster's unit is taken off the client (`OnUnitLeavingView`, called in both destroy paths of `World/Client/PacketHandlers/UpdateHandler.cs` ahead of the update that removes the unit), when the same caster starts another cast, and 2 s after the cast's expected end if the server's end never came. The healer's own stop does not end it: a failure sent for a cast that is still running would end that cast on the client. A cast gets its amount once: in a battleground HealComm-1.0 posts each announcement to raid and to battleground chat, and the second copy no longer repeats the cast start (one more "begins to cast" line was its only effect).
- Battlegrounds: the stop the bridge makes for LibHealComm-4.0 went out as party or raid chat. The library drops a message that is not on the channel it sends on itself, which in a battleground is INSTANCE_CHAT, and the client gives that name only to the battleground chat types (0x3E, 0x3F). A direct heal the library has recorded never expires on its own, so there a 1.12 healer's heal stayed on the target's frame until that healer's next heal of the same spell. `GroupAddonChatType` now sends the stop as battleground chat in a battleground. (From three reads: the client's chat-type table, the library's channel test and the bridge's code. Not seen in game.)
- The spell between proxied players, opt-in `HealCommAnnounceSpellId` (default false): `FormatDirectHeal` appends the spell being cast as a fifth field, `Heal/<target>/<amount>/<castMs>/<spellId>/`. HealComm-1.0, pfUI and LibHermesHealComm read fields two to four by position and ignore the rest; the group form cannot carry it (its trailing fields are target names). It is off by default because every 1.12 player in the group receives the message: an addon with a stricter parser than the three read would stop showing that healer's heals, and the gain is one case (a proxied healer out of range of a proxied observer, about 0.7% of announced heals). Inbound, `TryReadAnnouncedSpell` reads a fifth field whether or not the setting is on, and only if it is one of the direct-heal spell ids, so a crafted message cannot put an arbitrary cast on a player.
- `HealStop` is handled as `Healstop`. Of 27 logged, 21 arrived with no heal in progress and 6 during a cast the server reported failed; none during a cast that completed.
- `ScheduleNaturalCleanup` reads the expected end again on waking, so a pushed-back heal keeps its prediction until its new end.
- `World/Client/PacketHandlers/UpdateHandler.cs`: a player's race, class and sex from UNIT_FIELD_BYTES_0 go into the player cache.
- JimsPlus 1.2.7 (`Addons/JimsPlus/castbars/CastBars.lua`, `Frames.lua`): new sideband lines `JP_HC:S:<caster>:<spell>:<castMs>:<certain>:<target>`, `JP_HC:D:<caster>:<delayMs>` and `JP_HC:X:<caster>:<how>`, sent only for a synthesized (out-of-range) heal, and `JP_HC:R:<caster>` ahead of a repeated cast start (above); all only while the sideband handshake is live. The bar for that cast comes from them: the exact cast time, pushback, the end, and the text "Flash of Light » Tankname" or "Unknown Heal » Tankname". The separator is a guillemet: the cast bar font (FRIZQT__.TTF) has no arrow glyph. The incoming-heals checkbox above is `HealPrediction.lua`, with its place on the main page in `Options.lua` and its default in `Core.lua`.
- JimsPlus draws the incoming-heal bar itself (`Addons/JimsPlus/HealPrediction.lua`). With the amount on the client (`UnitGetIncomingHeals`, UNIT_HEAL_PREDICTION) the 1.14.2 frames still do not draw it: in the in-game test `UnitGetIncomingHeals` returned the announced amount and Blizzard's raid frames stayed empty, while a unit frame addon reading the same number showed the heal. While a switch is on, the file sizes the frame's `myHealPrediction` and `otherHealPrediction` textures (its own on a raid frame, added ones elsewhere), the player's heal first and other healers' after it, to the part that fits into the missing health, to the right of the health fill. The amounts come from LibHealComm-4.0 when an addon on the client has loaded it (`GetHealAmount` for the player, `GetOthersHealAmount` for everyone else, direct and channeled heals, refreshed on the library's callbacks): that covers the player's own heals and every announced heal, in view or not. Without the library they come from `UnitGetIncomingHeals` (refreshed on UNIT_HEAL_PREDICTION and the health events), which the proxy fills for other healers in view; JimsPlus asks the proxy for that amount only in this case, so a client that has the library gets no repeated cast start. Frames covered, each kind behind its own switch under the main one: the raid frames `CompactRaidFrame<n>` and `CompactRaidGroup<g>Member<m>`; the party frames `PartyMemberFrame<n>` and, under either the raid or the party switch, the raid-style party frames `CompactPartyFrameMember<n>`; the player frame; the target frame (for a target in the group). The party, player and target frames have no such textures, so two are added to each health bar. The list is rebuilt on a roster change and when combat ends. Not covered: the player's own heals when no HealComm library is loaded; a healer who runs no HealComm addon (nothing is announced). No Blizzard function is replaced or hooked. With the main switch off, or all four frame switches off, the drawing registers no events. Issue #578.
- JimsPlus settings (`Addons/JimsPlus/Options.lua`, chat lines in `Core.lua`): the incoming-heals switches sit on the main page, a main switch with the four frame switches under it, smaller, indented and greyed while the main switch is off; short client fixes share a row to make room for it; every description, tooltip and chat line is rewritten to the launcher's UI voice guide (what a setting does, a plain first line, no evaluation), while the existing labels are kept as they were; the Cast Bars description says what the proxy sideband adds to the bars (the server's exact cast time for every cast, channel start and end, heals of grouped healers out of sight); the keyring button's chat lines use the button's name (Bag Audit).
- Not changed: by default the amount the client's own incoming-heal API reads is still not supplied for a healer in range (the entry below; the JimsPlus checkbox above supplies it). Reusing a healer's previous amount for the same spell would be exact 67% of the time (6,965 of 10,465), so that was not done. The report that a cancelled heal's prediction stays on the frames was not reproduced in game (see Verification).

**Verification:** `HealCommAnnouncedHealTests` (66) and `PlayerClassOnSightTests` (3), with the server's packets going through the real handlers: the server's finish and failure each end an adopted heal with the right LibHealComm-4.0 stop, once for the two packets of one interrupt; the failure echo of an earlier cast of the same spell does not end the live heal (both opcodes), which then ends when it lands; a failure with no cast start does not end a synthesized cast; another spell completing does not; an announcement after the cast ended is dropped (both ways); a healer who came into range mid-cast; the identification table, including the ambiguous cells; unknown class and ambiguous heals cast as the stand-in; our announcement plain by default and carrying the fifth field when opted in; a received fifth field used, and four kinds that are not believed; `HealStop`; a pushed-back heal outliving its original end; the sideband lines and their absence without the handshake or for a heal in range; class, race and sex on sight. For the opt-in amount: the repeated start carries the same cast id, spell and visual, the time left, the target and the amount; JimsPlus is told first; the server's finish needs nothing further from the bridge; a healer leaving view (the bridge call, and the real destroy handler, where the failure precedes the destroy), a new cast by the same healer and a missing end each end the entry; the healer's own stop does not; the same announcement twice repeats the cast start once. The switch: off by default nothing is repeated; the JimsPlus H message, through the real sideband handler, turns it on and off again; the config key turns it on whatever the checkbox says; anything but AMOUNT 0 or 1 changes nothing. The stop's chat type follows the channel LibHealComm-4.0 is on. The harnesses of `MountCacheResetTests` and `ObservedDanceStopTests` now give their session a HealComm bridge, which the destroy paths call. Three tests of `HealCommRealCastAdoptionTests` now expect the stand-in where they expected Greater Heal. Red/green: with the server-end hook, the ended-cast drop, `HealStop`, the timer re-read and the class write switched off, the nine tests of those behaviours fail and the rest pass; with the cast end matched by caster and spell instead of cast id, the two echo tests fail; with the three cleanups of an attached amount and the battleground chat type switched off, the six tests of those fail; with the checkbox's flag ignored or the H case removed, the switch test fails, and with the once-per-cast check removed, the repeat test fails. Full suite: 1545 passed. In game (2026-11-19, live realm, two proxied clients, a priest and a warrior, party and raid; packet captures of both builds decoded):
- Stock 5.2.3: every heal of the grouped priest in range reached the observer as two cast starts, the server's and about 200 ms later a synthesized Greater Heal (87 in one session), and the JimsPlus and ThreatPlates bars both changed to Greater Heal, in and out of a duel. This build: one cast start per heal, the bars keep the real name, and no synthesized start for a healer in range in four captures.
- A stock defect found in the test: when a heal is cancelled before its announcement arrives (roughly the first 0.2 s), the announcement lands after the server's failure and the synthesized Greater Heal starts on a cast that is over. A combat-log cast bar (ThreatPlates on the nameplate) then showed "Greater Heal 0.0" until that healer's next cast (11 cases). This build drops such an announcement: no synthesized start, no stuck bar (11 cases).
- LibHealComm-4.0 frames (VuhDo): the prediction shows with the real spell and ends in the same millisecond as the server's finish or failure. On stock a strafe cancel's stop came 187 ms after the failure.
- Out of range: stock showed no cast bar. This build showed "Flash Heal" for the priest's 1.5 s heal and "Unknown Heal" for a 3 s heal on the JimsPlus party bar, with the LibHealComm-4.0 prediction.
- The checkbox: off, a frame reading only the client's own number showed nothing; on, it showed the heal and cleared it on land and on cancel, the JimsPlus bar did not restart, and the ThreatPlates bar restarted once. On the wire: `JP_HC:R`, then one repeat of the cast start with the same cast id, the time left and the amount (71 repeats, none on a cast it had not seen start, none twice). On stock the client's own number stayed empty for a healer in range although the synthesized start carried the amount.
- A cancelled heal's prediction staying on the frames was not reproduced on either build (about 60 cancels: forward, backward, jump, strafe). One VuhDo panel redraws 1 to 2 s late on both builds, which can look like it.
- Not tried in game: a battleground, a paladin or shaman, a 1.12 healer with pfUI, pushback.
- The JimsPlus drawing and settings (same day, same two clients, LibHealComm-4.0 loaded on both through a unit frame addon): with the switches on, the bars showed on the raid frames (the healer's own heal on the healer's client, the other healer's on the observer's, in view and out of view), the party frames, the player frame and the target frame, and cleared when the heal landed or was cancelled; turning one switch off removed only its bars; the settings page fits. The main switch with the frame switches under it replaced the four switches in a row after that run and was checked in game afterwards. The fallback without a library was run in the first version of the drawing (the proxy's amount, raid frames); it has not been run since on a client with no HealComm addon loaded.

## 2026-11-12 — A grouped healer's cast bar no longer changes to Greater Heal mid-cast

**Issue:** Reported with a video: a shaman in the observer's group started Lesser Healing Wave, the JimsPlus cast bar showed it for a moment and then changed to Greater Heal, a spell a shaman does not have. Other heals were reported the same way. The name on a JimsPlus bar is the one in the client's combat log (`SPELL_CAST_START`), so the client was being told a second cast had started. The HealComm bridge (`World/HealCommBridge.cs`) did that. A healer's addon announces a heal to the group only after its own client sees the cast start (HealComm-1.0 `Heal/<target>/<amount>/<castMs>/`, which is also what a proxied healer's LibHealComm-4.0 message is rewritten to), so for a healer in range the server's own SMSG_SPELL_START reaches the observer first and the announcement about the healer's round trip later. For every announcement the bridge synthesized an SMSG_SPELL_START, meant for healers out of range whose casts the server never sends. HealComm-1.0 names no spell, so the synthesized cast used a spell picked from the healer's class: Greater Heal for a priest, and also for any healer whose class the proxy has not learned (a party list entry carries a name and no class). `OnRealSpellStartFromOther` removed a synthesized cast when the real start arrived after it; the usual order, real start first, was not handled. The result for a healer in range was two casts on the client: the real one, then the guessed one on top of it.

**Change:** `World/HealCommBridge.cs`: `OnRealSpellStartFromOther` now takes the cast time and remembers, per player, the last cast-time cast the server started (spell and expected end; instants and creatures are not recorded, and expired entries are swept once the table holds 64). `TryAdoptRealCast`: an announcement from a healer whose remembered cast is still running, or ended less than 1 s ago, synthesizes nothing. The heal is still tracked, under the spell actually being cast, so the LHC40 start, stop and delay that LibHealComm-4.0 addons read are translated as before; the SMSG_SPELL_FAILED_OTHER and SMSG_SPELL_DELAYED that belong to a synthesized cast are not sent for it, because the server's own packets end and delay the real cast. The fallback end-of-cast timer identifies its cast by instance (an adopted cast has no CastId). `World/Client/PacketHandlers/SpellHandler.cs` passes the cast time. A healer out of range is unchanged: the cast is synthesized, under the guessed spell. One loss, accepted: the heal amount the client's own incoming-heal display reads from the synthesized cast is no longer supplied for a healer in range. With `DebugOutput`, each adopted heal logs `healcomm.real_cast_adopted`.

**Verification:** `HealCommRealCastAdoptionTests` (12): the real start through the SMSG_SPELL_START handler followed by the announcement leaves one cast start on the client and an LHC40 start naming the real spell (direct and group heal); no real start still synthesizes the cast with its heal prediction; the 1 s boundary; stop and delay of an adopted cast send no native packet and still translate; a synthesized cast keeps its native dismiss; one adopted cast's end timer does not end the next; instants and creatures are not recorded; the table is swept. With the adoption switched off, the five tests of the reported order fail (two cast starts, the second Greater Heal). Not yet confirmed in the field. A second report, Greater Heal shown for a priest's Flash Heal during a duel between two grouped players, is the same defect (Greater Heal is the class guess for a priest).

## 2026-11-04 — Size players and humanoid NPCs through the client's own display factor (pirate costume, gnomes, druid forms; #567 scope B, PR #573)

**Issue:** A Hallow's End trick-or-treat Pirate Costume drew the player as a goblin about twice the intended size. The transform update sets DisplayID 7113 (CreatureModelScale 1.5) and OBJECT_FIELD_SCALE_X 1.5 together. A 1.12 server puts a unit's whole display size into SCALE_X: Blizzard's own 1.8 server did (in a 2005 Blackwing Lair capture every creature's SCALE_X equals its display's CreatureModelScale), and Kronos does it for creatures and players alike (503 logged sessions: gnomes 1.15, female tauren 1.25 = CreatureModelScale 1.0 x ModelScale 1.25, cat form 0.9, travel form 0.8). The modern client applies the display's size from its own data on top of the object scale, so forwarding SCALE_X counted it twice: the costume drew at 2.25, every gnome player and gnome NPC at 1.32, cat form at 0.81, travel form at 0.64, tauren bear at 1.44, the bat costume at 0.09. Since May the proxy corrected NPCs and pets case by case; players were never covered.

**Change:** `World/UnitScale.cs` (new): the display factor the modern client applies, from its DB2 data (CreatureModelScale, or PlayerOverrideScale for a player when set; the race model's CreatureModelScale for a display with a CreatureDisplayInfoExtra row; CreatureModelData.ModelScale; the CreatureFamily and pet terms are in place for a later version). The CreatureDisplayInfo and Extra rows the proxy pushes as hotfixes override the stock rows. `World/Client/PacketHandlers/UnitScaleHandler.cs` (new): a player's or a humanoid NPC's scale goes out as SCALE_X / factor, so the client draws the 1.12 size; it is re-sent when the display changes. Creatures with a family and pets keep the May 2026 per-case code (`UpdateHandler.cs`, its NPC branch now skips humanoid displays while the tables are loaded; its player-only diagnostic branch is gone). The synthesized collision-height packet carries the same Scale for a translated unit (the client applies it as the unit's scale, so a different value there would snap the unit back on every mount and dismount), its height is the model's collision height times the drawn size, and a DisplayID change re-sends it; untranslated units keep the #359 formula. New `CSV/UnitScale{Displays,DisplayRaces,RaceModels,Models}1.csv`, generated from the 1.14.2 DB2 by `scripts/gen-unit-scale-csv.py`; a missing or empty table logs an error and leaves every size untranslated (nothing is loaded, or logged, on a TBC or WotLK server). The session's pet is never translated, so a mind-controlled humanoid or a humanoid guardian keeps the May pet path. `unit.scale.translated` is DebugOutput only. Held for a later version (PR #567 stays open as the reference): non-humanoid NPCs and pets, the creature-template query, the removal of the May tables and of the creature MOD_SCALE aura filter. The tauren CreatureDisplayInfo hotfix rows stay.

**Verification:** `UnitScaleTests` (the factor for every race, form and costume seen in the field, humanoid NPC race models, the family and pet terms, edge cases, the handler-level read of the 1.12 fields, and a source audit that lists every writer of a unit scale with its count), `UnitScaleDispatchTests` (through the real SMSG_UPDATE_OBJECT handler: a gnome player and a gnome NPC create reach the client at the server's size, a display-only update re-sends the scale with the new factor, a beast and the session's pet keep the May result; the three translated cases fail with the translation call removed), `CollisionHeightTests` (the drawn size for translated units; every height under the #359 Tarren Mill doorway bound of 3.012; the #359 formula's own cases unchanged). Replay of 503 logged sessions: players 12,773 sightings unchanged, 2,916 move to their 1.12 size (gnomes 1.32 to 1.15, travel 0.64 to 0.8, cat 0.81 to 0.9, female tauren 1.17 to 1.25, tauren bear 1.44 to 1.2); humanoid NPCs 140,649 unchanged, 8,425 move (gnome NPCs 1.32 to 1.15); 147,080 non-humanoid NPC sightings untouched. In-game check pending.

## 2026-11-02 — macOS: the proxy no longer crashes when the world connection starts encrypting

**Issue:** On macOS (Apple Silicon, 1.14.2 client, .NET 10 build) the proxy crashed as soon as the client acknowledged SMSG_ENTER_ENCRYPTED_MODE: `System.ArgumentException: The specified tag is not a valid size for this algorithm. (Parameter 'tagSizeInBytes')` at `AesGcm..ctor` in `WorldCrypt.Initialize` (`Framework/Cryptography/PacketCrypt.cs`). On macOS, .NET 8 and later take AES-GCM from Apple's CryptoKit, which only accepts 16-byte tags; the WoW protocol uses 12. The startup check `AesGcm.IsSupported` passes there, so it did not catch it, and its advice (OpenSSL through Homebrew) no longer applies: .NET 8+ does not use OpenSSL on macOS.

**Change:** `Framework/Cryptography/PacketCrypt.cs` taken from Xian55/HermesProxy as is (bee4d2cb, "fix(crypto): macOS AES-GCM fallback via BouncyCastle"; this file was identical to its version before that commit): `WorldCrypt` tries the platform `AesGcm` first and falls back to BouncyCastle's `GcmBlockCipher` on `ArgumentException` or `PlatformNotSupportedException`; the native path is unchanged on Windows and Linux. `Encrypt` takes spans (`World/Server/WorldSocket.cs`, the one caller). `BouncyCastle.Cryptography` 2.4.0 added to `Directory.Packages.props` and `Framework/Framework.csproj` (the version Xian55/HermesProxy uses). The `AesGcm.IsSupported` startup check in `HermesProxy/Server.cs` removed, as upstream did: the fallback covers it.

**Verification:** `WorldCryptTests` (Xian55/HermesProxy's, as is): tampered tags are rejected on both backends; native and BouncyCastle output are wire-compatible (those tests skip where the platform has no 12-byte native AES-GCM, such as macOS). Full suite on macOS: 1356 passed, 6 skipped, 0 failed. Field (2026-11-02, a 1.12.1 realm, 1.14.2 on an Apple Silicon Mac): the stock build crashed at the world connection; this build logs in and plays.

## 2026-11-01 — Hit chance on the character sheet: set bonuses counted, and correct from the first login

**Issue:** Reported by a player and reproduced on a warrior (Jimothy) on 2026-11-01: the character sheet's Hit % (addons such as ClassicCharacterStats read it from the client's UiHitModifier field) showed 0% at login with +1% hit bracers equipped and only jumped to the correct 3% after equipping +2% hit shoulders, and the Devilsaur Armor 2-piece bonus (+2% hit) never showed at all. Another proxy showed both correctly. Vanilla 1.12 has no hit field, so the proxy synthesizes it from aura 54 on equipped items' equip spells, on visible auras and in the spellbook. Two gaps. (1) Item templates come only from SMSG_ITEM_QUERY_SINGLE_RESPONSE, and the proxy queries the ones it is missing after it has parsed the SMSG_UPDATE_OBJECT that showed it the items. On the first login of a proxy process the player's create block was therefore synthesized with no equipped template cached, and nothing re-sent the fields until the next server-side player values update, which for an idle level 60 was the next equip. Every proxy process in the day's logs had exactly one login. (2) The server applies a set bonus as a passive aura with no visible slot (all 238 set spells in the 1.12.1 client's Spell.dbc carry SPELL_ATTR_PASSIVE) and no item template lists it, so none of the three sources could see a set bonus. Both gaps applied equally to the synthesized Spell Hit, Spell Crit and Spell Healing: of the set spells, 16 grant +healing, 14 +damage, 4 spell crit by school, 3 melee crit, 2 hit and 1 spell hit.

**Change:** `CSV/ItemSetSpells1.csv` (new): the 1.12.1 client's ItemSet.dbc (patch-2.MPQ) flattened to ItemSetId,SpellId,Threshold,RequiredSkill,RequiredSkillRank (471 rows, 172 sets; identical to the 1.14.2 client's ItemSetSpell table). `World/GameData.cs`: `LoadItemSetBonuses`; `GetActiveItemSetBonusSpells` counts the equipped pieces per set from the legacy template's ItemSet field, applies every set spell whose threshold is met and skips a set whose RequiredSkill the player lacks at RequiredSkillRank (Bloodvine Garb and Tailoring 300, for example); `ComputeMeleeRangedHitModifier`, `ComputeSpellHitModifier`, `ComputeSpellCritChance` and `ComputeEquipmentSpellStats` take those spells as a fourth source (a set spell that did reach an aura slot is counted once). `World/Client/PacketHandlers/SynthesizedPlayerStats.cs` (new): `SynthesizeVanillaPlayerStats` holds the computation the player field parse ran inline (`UpdateHandler.cs`), and `ResendSynthesizedPlayerStatsForItemTemplate` sends a values update with the synthesized fields (hit, spell hit, spell crit, +healing; not +damage, which the server pushes itself) when `HandleItemQueryResponse` (`QueryHandler.cs`) stores the template of an item the active player has equipped. DebugOutput event `stats.synth.resent_after_item_template`.

**Verification:** `ItemSetBonusTests` (6): two Devilsaur pieces give +2% hit, one piece gives none, a set spell already in an aura slot is counted once, a skill-gated set needs the skill rank, a piece whose template is not cached does not count, and the shipped CSV has the Devilsaur and Bloodvine rows. Field (2026-11-01, Kronos, a warrior, fresh proxy start): login with the +1% bracers, then the +2% shoulders, then both Devilsaur pieces. Confirmed by the owner.

## 2026-10-29 — Carry say and yell addon messages on a proxy-only channel (1.12 players saw proxied players shouting, PR #569)

**Issue:** Several players on native 1.12 clients reported players on the proxy "constantly in the shouting animation". Since Classic 1.13.3 an addon can send its hidden messages to SAY and YELL; Nova World Buffs shares its timers by addon yell 30 s after login, on every zone change, on taking and leaving a flight, every ten minutes and at each buff drop. The proxy forwarded these as 1.12 say and yell chat in the addon language. The 1.12 client plays the shout animation on every yell and the talk animation on every say it receives, before it looks at the language, and shows no text for an addon-language message, so every 1.12 player in range saw the sender shout with nothing said. The modern client never animates an addon message, so proxied players saw nothing on each other. Unchanged since before v5.2.1; not a regression of the October releases.

**Change:** `World/AddonSayYellCarrier.cs` (new, pure): the carrier format ("JPY1", type, map, x, y, prefix, body) and the listen-range rule (ListenRange.Say 25 yd and ListenRange.Yell 300 yd, the server defaults, plus a margin, same map, horizontal plane). `World/Server/PacketHandlers/ChatHandler.cs` (`HandleAddonMessage`): a say or yell addon message goes to the 1.12 server as an addon-language message on a custom channel with a random name with the sender's position, instead of as say or yell chat. `World/Client/PacketHandlers/ChatHandler.cs`: a message on that channel is decoded, range-checked against the session player and re-dispatched as the say or yell addon message it was, down the existing path (registered-prefix check, bridges, `ChatPkt`), so the client receives what it received before; anything else on the channel is dropped; the channel's notifications never reach the client (`OnAddonCarrierChannelNotify`). `World/Client/PacketHandlers/CharacterHandler.cs` and `World/Server/PacketHandlers/MovementHandler.cs`: the channel is joined at login and again after every world port. `AddonSayYellCarrier` (HermesProxy.config, default `true`) turns the carrier off and restores the forward as 1.12 chat. A carrier message in any language but the addon language is dropped: a proxy always sends it in the addon language and a 1.12 client cannot. `GlobalSessionData.cs` (`OwnPosition`), `Server/PacketHandlers/MovementHandler.cs`, `Client/PacketHandlers/MovementHandler.cs`: the session player's position from its own movement packets, the login position and teleports. `addon.say_yell.carried`, `addon.say_yell.received` and `addon.say_yell.channel_joined` are DebugOutput only; `addon.say_yell.channel_refused` (the server refused the channel: no proxied player hears this player's say or yell addon messages) stays always on. Known differences from a real yell: a custom channel is per faction on a stock core, and two groups in different copies of one instance would hear each other (no addon yells inside instances today). 1.12 players never received anything usable from these messages, and lose nothing.

**Verification:** `AddonSayYellCarrierTests` (30 cases: round trip with tabs and high bytes in the body, the longest message, rejected inputs, the range rule, the type and channel predicates). Suite 1383/1383. Field (Kronos, 2026-10-29, one proxied client and a native 1.12 client beside it): on the stock build an addon yell made the 1.12 client play the shout with no text (the 1.14 client showed nothing); on this build the channel join was accepted, every addon yell came back from the server as a channel message about 200 ms later and reached the sending client as a normal yell addon message (prefix and body intact, a 255-byte body included), membership survived a world port, no channel appeared in the client's list, and the 1.12 client stayed still. Not yet checked in the field: delivery to a second proxied player and the range cut-offs.

## 2026-10-27 — Another player's Evocation showed nothing when it was their first channel since coming into view

**Issue:** A party mage's Evocation sometimes showed nothing on this client; the mage just stood there (2026-10-20, also reported by another player). The player's own Evocation always showed, and other players' showed most of the time. Kronos sets UNIT_FIELD_CHANNEL_OBJECT only for a channel with a target other than the caster (Arcane Missiles, Blizzard) and clears it when that channel ends. The proxy forwards the clear as one empty channel object and sends no other until the unit is created again. Evocation is self-channeled (Spell.dbc AttributesEx 0x40) and gets no channel object, so an Evocation cast before the mage's first targeted channel since coming into view (a login, a zone-in, coming into range) reached the client with no channel object at all. In five earlier captures, 6 of 23 party Evocations were sent that way, each the mage's first channel since coming into view, the one seen with nothing among them; the other 17 followed an Arcane Missiles or Blizzard. A native server (TrinityCore `Spell::SendChannelStart`) lists the caster as its own channel object for a self-channeled spell. Same shape as #383, where ritual participants had the channel spell, no portal object, and stood idle.

**Change:** `World/Client/PacketHandlers/UpdateHandler.cs` (UNIT_CHANNEL_SPELL, units other than the session player): when a self-channeled spell starts and the unit has no channel object (none in the update and none from an earlier one), the caster is sent as its own channel object; when that channel ends, an empty channel object is sent, as for one the server clears. A channel object from the server, the #383 portal and the session player's own channel are unchanged. `World/GameData.cs`: `SelfChanneledSpells`, loaded from the new `CSV/SpellSelfChanneled1.csv` (94 spells), which `scripts/extract-gcd-csv.py` now writes from the 1.12 Spell.dbc (AttributesEx & 0x40, without the castable filters, since NPCs channel these too). Hellfire, Tranquility, a bandage used on oneself and the other spells in that list take the same path; only Evocation was tested in game.

**Verification:** `ObservedSelfChannelObjectTests` (7) through the real SMSG_UPDATE_OBJECT handler: another player's Evocation lists the caster, its end clears it, and a player coming into view mid-Evocation is created with it; a bandage on another player keeps the server's object; an object from an earlier update is not replaced; a targeted channel (Arcane Missiles) is unchanged; the session player's own Evocation is unchanged. The first three fail without the change. Full suite 1360/1360. SpellOffGcd1.csv and Spell1sGcd1.csv regenerated from the same client are byte-identical to the committed ones. Field (2026-11-01, Kronos PTR, two clients, the mage just come into view each time): on v5.2.3-beta.1 the mage's Evocation (18:07:11) arrived with no channel object and showed nothing; after a Blizzard (18:07:27) left an empty channel object, its next Evocation (18:07:36) showed. With this change the Evocation (18:09:15) arrived with the mage as its own channel object, which was cleared to an empty one at its end (18:09:23), and showed. Confirmed by the owner.

## 2026-10-21 — An aura's looping animation stuck after a loading screen (Skull of Impending Doom)

**Issue:** A player who left a battleground with the Skull of Impending Doom's buff (spell 5024) up stayed in its pose after the teleport, long after the buff ended. Reproduced on Kronos PTR on 2026-10-21 by a relog, a BG leave and a /reload with the buff up; a later map change cleared it, and the same buff used with no loading screen ended normally. In every stuck case the client got the buff in two full aura lists (SMSG_AURA_UPDATE, UpdateAll) and then one removal. The second list is the proxy's own re-send on CMSG_LOADING_SCREEN_NOTIFY(Showing = 0), added in April so the buff bar comes back after a /reload (Kronos re-sends nothing). It fires at the end of every loading screen, so after a login or a far teleport it repeated the list the player's create had just given, each entry with a new CastID, and after a /reload it re-listed every buff the client still showed. A buff whose visual is a looping animation then kept the animation after its removal. Power Word: Shield, re-listed the same way, left nothing visible. Each repeat also gave the combat log a second "aura applied" entry per buff.

**Change:** `World/Server/PacketHandlers/CharacterHandler.cs` (`HandleLoadScreen`): Showing = 1 clears a mark that the session player's create sets (`World/Client/PacketHandlers/UpdateHandler.cs`, both create types; `GameSessionData.SelfCreatedSinceLoadingScreenShown`). At Showing = 0 the re-send is skipped when the mark is set (login, far teleport: the create inside the loading screen has listed the auras). Otherwise (/reload, or any loading screen with no create) an empty full aura list goes first, then the full list as before, so every buff is listed on empty slots, as a login's create does. DebugOutput events `aura.loading_resend.skipped_after_create` and `aura.loading_resend.cleared_first`. Kill switch `AuraResendAfterLoadFix` (default on).

**Verification:** `AuraResendAfterLoadTests` (7) through the real SMSG_UPDATE_OBJECT handler and the real loading-screen handler: a create inside the loading screen gives the only list; two teleports give one list each; a /reload gives an empty list, then the full list; a create before the loading screen, or another player's create inside it, does not skip the re-send; a /reload with no buffs sends one empty list; the kill switch off re-sends as before. Five of them fail with the fix off. Field (2026-10-22, Kronos PTR, a mage): with the buff up, a relog (09:36:31, re-send skipped), a /reload (09:37:17, empty list then the full list) and an Arathi Basin leave (21:11:19, re-send skipped) each ended the pose with the buff; a /reload as a ghost and a mounted /reload kept the buff bar, its timers and the mount normal. A plain use of the Skull shows one cycle of its animation and then a held pose until the buff ends, on the stock build too: the client's normal look for this buff.

## 2026-10-18 — A resisted or immune spell no longer leaves its caster stuck in the casting pose

**Issue:** A priest's Mind Control resisted by a player left the priest stuck in the casting pose, seen from the victim's client and kept through the next successful cast (Kronos PTR, 2026-10-18 18:37). The 1.12 SMSG_SPELL_GO for that cast carried a miss-count byte of 2 followed by one miss entry (the target, Resist) and the target section. The proxy's phantom-miss check zeroed any count whose entries would not fit, read the real entry as the target section, failed the parse (`spell.parse_failed`) and dropped the GO, so the client never saw the cast complete. The same shape is in the history twice more: an immune Mind Control on a creature (2026-10-13) and a resisted Drain Soul (2026-08-21); the 87 phantom skips on record all have the byte 1 with no entry.

**Change:** `World/Client/VanillaSpellGoMissCount.cs` (new, pure): on a 1.12 GO the miss count is the declared count, or the first lower one, whose entries (GUID, miss type up to Reflect, the reflect byte) and target section (flags, packed GUIDs, locations, string, then the ammo block for Projectile casts) consume the rest of the packet exactly. `World/Client/PacketHandlers/SpellHandler.cs` (`HandleSpellStartOrGo`) uses it before the phantom check, which now runs only when no count fits. `spell.spell_go.misscount_resolved` (declared and resolved counts) is DebugOutput only; `spell.spell_go.phantom_misscount_skipped` stays always-on for a shape nothing fits.

**Verification:** `VanillaSpellGoMissCountTests` (8) with the three captured packets byte for byte, the phantom byte, a matching count, a reflect, a Projectile cast and a packet nothing fits. Field (Kronos PTR, two boxes): on 5.2.2-beta.1 the resisted Mind Control's GO failed to parse on both clients (2026-10-18 18:37:11) and the priest stayed in the casting pose through the next successful Mind Control; with this change a Mind Control cast into Will of the Forsaken's immunity arrived with the same miss byte 2 and one entry (21:54:49), `spell.spell_go.misscount_resolved` (2 to 1) fired on both clients and the priest's cast ended normally. Confirmed by the owner. Not covered: another player's JimsPlus cast bar showing a channel after a channeled spell misses (a separate JimsPlus fix).

## 2026-10-18 — JimsPlus: no channel bar for a channeled spell that missed

**Issue:** After another player's channeled spell missed its target (resisted or immune), the JimsPlus cast bar showed that player channeling it for the spell's whole duration (60 s for Mind Control). JimsPlus starts a channel bar when the combat log reports the cast's success, and ends it when the proxy reports the caster's channel cleared or the caster's channel aura fades. A missed channel never starts, so neither came (2026-10-18, Kronos PTR: a Mind Control cast into Will of the Forsaken's immunity at 21:54:49; the victim's client got the cast start and the GO with the miss, and no channel). This was hidden until the resisted or immune GO fix (PR #559): before it, that cast's GO was dropped.

**Change:** `Addons/JimsPlus/castbars/CastBars.lua`: a SPELL_MISSED of a channeled spell from the caster within 0.25 s of that spell's success ends the channel bar, as a completed cast; a miss seen just before the success keeps the bar from starting. A miss while the caster is already channeling (a later tick, an Arcane Missiles missile) leaves the bar alone.

**Verification:** Lua 5.1 parse (luaparse) of the patched file and of beta's copy. Field (Kronos PTR, two boxes, 2026-10-18): before, at 21:54:49 the victim's target bar showed the priest channeling after an immune Mind Control; with this change the immune casts at 22:23:14, 22:33:50 and 22:34:40 closed the bar with the cast and showed no channel. Confirmed by the owner.

## 2026-10-18 — JimsPlus: a landed Mind Control no longer shows as Failed

**Issue:** When a priest's Mind Control landed, the JimsPlus cast bar for the priest could show "Failed" and vanish while the priest was channeling. JimsPlus fails a unit's cast when a crowd-control aura lands on it, and Mind Control is on that list. On a 1.12 server a landed Mind Control also puts a "Mind Control" aura on the priest itself, the channel's own aura, and the proxy sends it with no caster, so it read as a crowd control on the priest (2026-10-18, Kronos PTR: the GO at 22:22:21.779 started the channel bar, and the update 1 ms later carried the Mind Control aura on both the victim and the priest).

**Change:** `Addons/JimsPlus/castbars/CastBars.lua` (SPELL_AURA_APPLIED): a crowd-control aura with the same name as the unit's current cast, applied by that unit or with no caster, is the cast's own aura and leaves the bar alone. A crowd control from another caster still fails the cast.

**Verification:** Lua 5.1 parse (luaparse) of the patched file. Field (Kronos PTR, two boxes, 2026-10-18): before, the Mind Control that landed at 22:22:21 showed Failed on the victim's target bar while the priest channeled; with this change the ones that landed at 22:33:29, 22:34:10 and 22:34:52 showed the priest channeling until each ended. Confirmed by the owner.

## 2026-10-18 — Stuck moving at the start or end of a Mind Control

**Issue:** Around a Mind Control on a proxied player, the unit sometimes kept moving with keys nobody was pressing. At the end (the Mind Control broke, ran out, or was broken with Will of the Forsaken) the freed player kept running or strafing the way the priest had been steering until they pressed the key of that direction, or a key pressed right after control came back was cancelled for a moment. At the start, a player strafing when the Mind Control landed went on strafing on the priest's screen with no key pressed, until the charm broke out of range. The 1.12 server relays a controlled unit's movement packets to every client in range, and a packet sent by the previous controller just before a hand-over arrives after it. The 1.14 client applies such a relay to the unit it is moving like to any other unit: the relayed flags replace its own and its heartbeats carry them from then on. 2026-10-18, Kronos PTR, two boxes: end, CONTROL_UPDATE(player, On) at 18:27:01.156, the relayed forward at .203, forward heartbeats with no key from .688 until W at 18:27:10.875; at 18:30:35.953 a relayed strafe kept the player strafing 7 s until a strafe key; after Will of the Forsaken a relayed stop at 18:26:40.047 cancelled a strafe started at 39.984. Start, the priest's client named the victim in CMSG_SET_ACTIVE_MOVER at 18:52:02.469, the victim's own forward+strafe packet arrived relayed at .484, and the priest's client strafed the victim about 33 yd away (the same at 18:52:20.547).

**Change:** `World/Client/PacketHandlers/MovementHandler.cs` (`HandleMovementMessages`): a relayed movement packet (legacy MSG_MOVE_*) is dropped when it is for the unit this client is moving: the player's own GUID while the player has control (`LastObservedHasControl`), or the unit the client last named in CMSG_SET_ACTIVE_MOVER (`GameSessionData.ClientActiveMover`, set in `World/Server/PacketHandlers/MovementHandler.cs`). A movement relay for the unit a client moves itself is stale. The one such relay Kronos sends outside a hand-over, a MSG_MOVE_TELEPORT for the player's own unit at every world entry (login, far teleport, battleground exit, after the player's own create), is dropped with the rest: in 16 stock-build entry pairs it carried the create's position, facing, time, fall block and transport exactly, plus a ROOT the server also sends as acked SMSG_MOVE_ROOT packets, so dropping it changes nothing (19 entries on the 2026-10-20 to 10-23 fix builds agree), while a copy applied late would snap the player back, re-root the client after the UNROOT, or free its pending acknowledgements. Relays for a unit the client does not move go through as before, so a victim still sees their character steered and the priest still sees the victim walk again after the charm. DebugOutput event `movement.mover_relay_dropped` (opcode, unit, is_self).

**Verification:** `ControlledUnitRelayTests` (7) through the real handler, including the 18:27:01 order (control back, then the relayed forward) and the 18:52:02 order (the victim's relay before the take-over forwarded, the one after it dropped, forwarded again once the client releases the unit); the two take-over tests fail with the new rule disabled. Field (Kronos PTR, two boxes, 2026-10-18 21:53 to 22:03): the late packet was dropped at three take-overs on the priest's client (21:58:38, 22:01:25, 22:02:12) and at two control returns on the victim's (21:55:20, 21:59:13), and no movement without a key followed any of them. Confirmed by the owner.

## 2026-10-18 — Mount speed kept after Will of the Forsaken under a Mind Control

**Issue:** A mounted player Mind Controlled by a priest who broke free with Will of the Forsaken was dismounted but sometimes kept running at mount speed, until the next mount or dismount (2026-10-18, Kronos PTR, two boxes: 14.0 yd/s unmounted for 16 s from 18:52:57; two earlier tries were back to normal speed 0.2 s after the Will). Will of the Forsaken dismounts the victim while the priest still controls it, so the 1.12 server sends the victim's new run speed to the priest's client as a forced speed change, then ends the control, and passes the speed on to the victim only once the priest's client acknowledges it. When the speed change and the end of the control reach the 1.14 client together, it sends CMSG_SET_ACTIVE_MOVER (and CMSG_FAR_SIGHT) first and the acknowledgement after (18:52:57.766: SET_ACTIVE_MOVER(0), FAR_SIGHT 0, SET_ACTIVE_MOVER(priest), then the acknowledgement at .781), and the server ignores an acknowledgement for a unit the session no longer moves. In the two tries that recovered, the two packets reached the priest's client apart and it acknowledged before the release.

**Change:** `World/Server/ControlReleaseAckOrder.cs` (new): a forced speed change for a unit other than the player is remembered just before it goes to the client (`World/Client/PacketHandlers/MovementHandler.cs`, `HandleMoveForceSpeedChange`). When the client releases that unit before acknowledging it (`HandleMoveSetActiveMover`, `HandleFarSight`), what it sends to the server from then on is held in order (`WorldSocket.SendPacketToServer`) and goes out right after the acknowledgement (`HandleMoveForceSpeedChangeAck`), so the server receives the acknowledgement while the priest still moves the unit. The acknowledgement follows the release within a client frame (15 ms at 18:52:57), which is how long a hold lasts. A transfer (the suspend pauses the client's movement) resets the gate, taking the unit over again forgets what was expected for it, and a hold that reaches 16 packets is let go as it stands (always-on event `movement.release_hold_overflow`, which should never fire). The player's own acknowledgements are untouched: the server accepts them whenever they come. DebugOutput event `movement.release_ack_first` (opcode, unit, held count).

**Verification:** `ControlReleaseAckOrderTests` (10), including the 18:52:57 order (the acknowledgement first, then SET_ACTIVE_MOVER(0), FAR_SIGHT, SET_ACTIVE_MOVER(priest), SPLINE_DONE and FALL_LAND in order), the 18:26:39 order (acknowledged before the release, nothing held), a far-sight-first release, two changes, the 16-packet bound, the transfer reset, and the real server handler registering the victim's speed change but not the player's; the hold and registration tests fail with either part disabled. Field (Kronos PTR, two boxes, 2026-10-18 22:01:27 and 22:02:13): both mounted Wills hit the failing order; each time the acknowledgement went out ahead of five held packets (`movement.release_ack_first`), the victim got its unmounted speed 187 ms after the release and ran at 7.0 yd/s. Confirmed by the owner.

## 2026-10-18 — Another player's mount not shown after a portal (#417 symptom 2)

**Issue:** An observed player could run at mount speed with no mount shown (#417, 2026-07-11 report; sightings on 2026-10-14 after a mage portal). Reproduced on two boxes on 2026-10-18 (Kronos PTR): a mage's last view of a mounted dwarf was mount 14346 (22:52:37), the mage took a same-map portal (22:52:53), the dwarf followed and came back into view unmounted (22:52:55), and mounted the same mount again (22:53:17). The mage's client got the mount display 14346 and the run speed 14.0 and showed no mount; the observer has to take the portal first for it to happen. The server and the proxy delivered every packet; the client shows nothing for the same mount it last showed on that player before the player left its view. Separately, the proxy's update builder skips a mount display equal to its own cache, which would also drop a 0 sent right after an unmounted create.

**Change:**
- `World/Objects/UpdateFieldsArray.cs`: `ForceUpdateField`, which marks a field changed even when the stored value is equal; every version's `ObjectUpdateBuilder.cs` uses it for UNIT_FIELD_MOUNTDISPLAYID, so the field goes out whenever the update carries it, including the 0 of the reset below, which equals the cache after an unmounted create.
- `World/Client/MountCacheResetTracker.cs` (new): remembers the mount display each other player was last given. When such a player is created again unmounted after having been given a non-zero mount, the next values update giving that same mount gets a 0 first; a different mount, a dismount, or a create that carries the mount needs none.
- `World/Client/PacketHandlers/UpdateHandler.cs`: such a mount is held back from its update and sent after the containing update packet, as two packets of its own: mount display 0, then the mount (`FlushPendingMountCacheResets`). With the 0 first, the client shows the mount. Players only, never the session player. DebugOutput event `unit.mount.cache_reset`. Kill switch `MountCacheResetSynth` (default on).

**Verification:** `MountCacheResetTests` (8): the tracker alone (a remount after an unmounted re-create needs a reset; none after a dismount was last seen, for a different mount, or for a create that carries the mount) and the real SMSG_UPDATE_OBJECT handler with 1.12 creates, an out-of-range block and mount changes (the 22:53:17 order gives the dwarf mount null in the server's block, then 0, then 14346, each in its own packet; a first mount in view and a remount after a seen dismount go out as sent; the kill switch off sends the mount as sent). The two reset tests fail with the reset disabled. `MountDisplayForcedEmitTests` (2). Field (2026-10-19, the same two boxes, Kronos PTR): the mage took the portal first, the dwarf followed and mounted 14346 again, and the mage's client showed the mount (`unit.mount.cache_reset` for the dwarf at 09:40:47.367). Side effect: the client plays its dismount sound at that remount, with no animation.

## 2026-10-18 — Another player stuck dancing

**Issue:** A player who used /dance kept dancing on other proxied clients whenever they stood idle, long after they had moved on; their running animation was normal (2026-10-17, live Kronos, Stratholme group: a warrior who danced at 22:50:14 kept dancing on the owner's client, and nothing in the server's packets ended it until a model change at 23:16:21). Kronos sends /dance as SMSG_EMOTE 10 only, with no stop when the dancer moves, and on the 1.14 client another player's dance keeps playing through the dancer's movement, sitting, combat and one-off emotes (eat). On two boxes on the stock build, every dance stayed on the observer's client (2026-10-19). The session player's own dance has been ended on a move start since May (`LastLoopingEmoteId`); other players had nothing. It shows most in groups, where players stay in each other's view.

**Change:** `World/Client/PacketHandlers/ChatHandler.cs` (`HandleEmote`): another player's looping emote (the same id set as the session player's, today 10) is remembered in `GameSessionData.ObservedLoopingEmotes`, and a server SMSG_EMOTE 0 forgets it. `World/Client/PacketHandlers/MovementHandler.cs` (`HandleMovementMessages`): on that player's next translational move start (the same edges as the observed bow retract: start forward, back, strafe, jump, swim) the client first gets SMSG_EMOTE 0 for the player, once. `UpdateHandler.cs`: a player leaving view (destroy, out of range) is forgotten, as the dance ends there too. DebugOutput event `emote.loop.broken_by_observed_move`. Kill switch `ObservedDanceStopSynth` (default on).

**Verification:** `ObservedDanceStopTests` (7) through the real SMSG_EMOTE and movement-relay handlers: a dance then a move start gets SMSG_EMOTE 0 before the move, once; a one-off emote in between leaves the stop owed; a server emote 0 means none is added; turning alone does not stop it; leaving view forgets it; no dance, no stop; the kill switch off sends nothing. Three of them fail with the stop disabled. Field (2026-10-19, Kronos PTR, two boxes): the mage danced, then walked backwards, and the dance ended on the dwarf's client; the owner: confirmed (`emote.loop.broken_by_observed_move`, MSG_MOVE_START_BACKWARD, 09:39:32.731).

## 2026-10-17 — Quest reward page left open after a turn-in from an NPC's quest list

**Issue:** After turning in a quest picked from an NPC's quest list, the reward page (the one with Complete Quest) sometimes stayed open; the player had to close it and click the NPC again. In the captures this happened in 12 of 12 turn-ins where the list still held another quest and the completion carried neither launch bit, and in 0 of 111 other turn-ins with both bits clear. The client sends CMSG_CLOSE_INTERACTION 4 to 22 ms after the completion when it closes the page itself; in the stuck cases that packet came 1.3 to 5.5 s later, from the player. A native server sets LaunchQuest for every quest-giver turn-in and the client then re-asks the NPC; the proxy set it only when a follow-up quest was known from a cached template (2026-05-02 change), which left the client in a state no native server produces.

**Change:** `World/Client/PacketHandlers/QuestHandler.cs`: the quest-list handler records the greeting (giver, quest IDs) in the session state, and the completion translator sets LaunchQuest when that greeting, for the current NPC, listed anything besides the completed quest; the legacy server answers the client's hello with the remaining list or the single remaining quest's dialog, which refills the page. Follow-up quests and gossip NPCs decide as before (`GameSessionData.DecideQuestCompleteLaunch`). `World/Server/PacketHandlers/QuestHandler.cs`: a forwarded CMSG_QUEST_GIVER_HELLO clears the recorded greeting. `GlobalSessionData.cs`: the greeting record and the decision. The `quest.complete.launch_decision` event gains `npc_has_gossip_flag` and `greeting_other_entries`. No timers, no synthesized packets.

**Verification:** `QuestCompleteLaunchDecisionTests` (13). Field (Kronos, 2026-10-18, Duke Nicholas Zverenhoff at Light's Hope Chapel, the repeatable Corruptor's Scourgestones with The Archivist still offered): on 5.2.2-beta.1 the reward page stayed open on both turn-ins and was closed by hand 2.9 s and 1.2 s later; with this change the completion carried LaunchQuest, the client asked the NPC again 6 ms later and the quest list came back 0.2 s after that.

## 2026-10-17 — Dismount before a flight activation (flight refused while mounted)

**Issue:** Clicking a flight path while mounted was refused by the 1.12 server ("already mounted", SMSG_ACTIVATE_TAXI_REPLY 8) and the taxi map stayed open; the player dismounted by hand and clicked again. In the captures 22 flights were activated while mounted, 14 refused, each followed by a hand dismount 0.35 to 1.57 s later and a second click; those 14 are the only refused flights in the whole history. The 1.14 client never dismounts for a flight: with its auto-dismount option on (the default) it sends the activation while mounted and expects the server to dismount it, as a modern server does on activation.

**Change:** `World/Server/PacketHandlers/TaxiHandler.cs` (`HandleActivateTaxi`): before the direct or express activation is forwarded, the proxy cancels every mount aura in the player's cached aura slots with the 1.12 CMSG_CANCEL_AURA, on the same server connection, so the server reads the dismount before the activation (`taxi.dismount_before_activate`, DebugOutput only); the cancel runs only when an activation is forwarded, so a multi-hop click for which no route is found dismounts nobody. The cancel is the one CMSG_CANCEL_MOUNT_AURA already used, factored into `WorldSocket.CancelLegacyMountAuras` (`World/Server/PacketHandlers/SpellHandler.cs`); the slot selection is `GameSessionData.MountAurasAmong`. Unmounted players send nothing extra: the cancel runs only when the player's cached mount display id is non-zero, the same test the client makes, so a stale aura slot can never cancel anything.

**Verification:** `TaxiDismountBeforeActivateTests` (4). Field (Kronos, 2026-10-18, a warlock on its Felsteed, same flight master and destination on both builds): on 5.2.2-beta.1 the activation was refused (PlayerAlreadyMounted); with this change the proxy cancelled the Felsteed aura (5784) first, the reply was Ok and the flight started.

## 2026-10-17 — Exploration quest title not tagged "(Complete)" until turn-in (#193)

**Issue:** An exploration quest's objective showed complete but its title was not tagged "(Complete)" until turn-in (#193; the screenshot is quest 984 How Big a Threat?). Kronos sends an exploration quest with no objectives and Flags carrying 0x4 (Exploration) but not 0x2 (984 arrives as 0xC), and the proxy builds no objective for it. The 1.14 client marks the quest's single objective line complete from the log slot's completion bit alone, but tags the title of a quest with no objectives only when its Flags also carry 0x2 (completion by a server event), so the title could not be tagged before turn-in. In the proxy's captures 309 of 1,483 distinct quests have no objectives: 58 carry 0x2 (escorts and scripted events, which already tag), 11 carry 0x4 without 0x2 (exploration: The Fargodeep Mine, The Jasperlode Mine, How Big a Threat?, ...), and 240 carry neither (deliveries: speak with, travel to).

**Change:** `World/Client/PacketHandlers/QueryHandler.cs` (`HandleQueryQuestInfoResponse`): after the objectives are built, a quest with no objectives and the Exploration flag gets `CompletionEvent` (0x2) before it is cached and sent, so the template cache answers later queries with it too. Escorts (already 0x2), deliveries (neither bit) and quests with objectives keep the flags the server sent. `World/Enums/QuestFlags.cs`: `CompletionEvent`, the modern name of 0x2 (same value as `PartyAccept`). `World/Client/WorldClient.cs`: the handler test seams other test branches already add (`AttachSessionForTest`, `DispatchLegacyPacketForTest`, `ClientSendSpyForTest`), identical text.

**Verification:** `QuestCompletionEventFlagTests` (12), through the real handler table with 1.12 quest query responses carrying the flag values Kronos sends for the named quests: exploration quests gain 0x2; escorts, deliveries and quests with a kill or money objective keep the server's flags; the cached template carries the flag. The four exploration tests fail without the change. Field (Kronos, 2026-10-18, 984 How Big a Threat?, accepted and the area reached on each build): on 5.2.2-beta.1 the quest arrived with flags 0xC and the title stayed untagged; with this change it arrived with 0xE and the title showed "(Complete)" as soon as the area triggered. Not covered: an objective-less exploration quest that Kronos sends without 0x4 (by its text, 2866 The Ruins of Solarsal is one) still tags only at turn-in.

## 2026-10-17 — Own counters for the proxy's synthesized movement packets; the transport-clear teleport and the post-teleport run-speed reassert removed (P1-2)

**Issue:** Three movement packets the proxy synthesizes for the player went out with MoveCounter 0: the SMSG_MOVE_SET_RUN_SPEED that restores the cached run speed when the player regains control, and the SMSG_MOVE_UNROOT of both taxi landings (a normal flight and a flight resumed across login). The 1.12 server sends every SET-class packet with counter 0 too, so the client's acknowledgements of these looked like acknowledgements of server changes and were forwarded to the server, for changes it never sent. Two other synthesized packets never took effect at all. The deferred transport-clear SMSG_MOVE_TELEPORT (login and world port) and the SMSG_MOVE_SET_RUN_SPEED reasserted after a world port were built while the proxy translates the player's own create block, so they went out 1 to 3 packets ahead of the SMSG_UPDATE_OBJECT carrying that create, and the client drops a movement packet for a unit it has not received yet. Across 490 field logs the transport-clear was sent 752 times and acknowledged 0 times (an applied teleport is always acknowledged), and in the 2026-10-14 to 10-16 captures the reassert was never acknowledged either. The reassert could not have changed anything even if delivered: it copied the run speed read from the create's own movement block, which the translated create already carries to the client (`ObjectUpdateBuilder` writes the same `RunSpeed`). The only recorded delivery of the transport-clear after the create, a 2026-05-17 experiment, teleported a passenger off a zeppelin into the ocean.

**Change:** The three surviving synthesized packets carry their own counters so their acknowledgements stay in the proxy. The two that never took effect are removed rather than moved after the create, where they would take effect for the first time, right after a create whose movement block already carries the destination state. `World/Client/SynthMoveCounters.cs` (new): one counter per site, 0xFFFFFF05 (regain-control run speed), 0xFFFFFF06 (resumed-taxi landing unroot), 0xFFFFFF07 (taxi landing unroot), in the reserved range of the carried-root cure (0xFFFFFF02) and the charge strafe-latch pair (0xFFFFFF03/04); written at the three sites in `World/Client/PacketHandlers/MovementHandler.cs`. `World/Server/PacketHandlers/MovementHandler.cs`: the speed-change and force acknowledgement handlers keep an acknowledgement carrying one of these counters instead of forwarding it (`movement.synth_ack_swallowed`, DebugOutput only); for the unroot the check runs before the carried-root range test, which would otherwise take these values under its always-on event. The SMSG_MOVE_ENABLE_GRAVITY and SMSG_MOVE_UNSET_CAN_FLY of the taxi landings keep counter 0: 1.12 has no such acknowledgements and the proxy already discards them. Removed with the transport-clear: its dispatcher in `UpdateHandler.ReadMovementUpdateBlock`, its arming at login (`CharacterHandler.cs`) and at SMSG_NEW_WORLD, `FireDeferredTransportClearSynth`, `TransportClearGate` and its tests, `DeferredTransportSynthMode` with `PendingDeferredTransportSynth`, the 0xFFFFFFFF teleport sentinel with `PendingSyntheticTransportClearAckCounter` and its drop in `HandleMoveTeleportAck`, and the always-on `movement.transport_clear.synthesized`, `deferred_skipped`, `send_completed`, `send_failed` and `ack_dropped` events. Removed with the reassert: its arming at CMSG_WORLD_PORT_RESPONSE and `PendingPostTeleportRunSpeedReassert`; every self create still seeds the run-speed cache the regain-control restore reads. `LastObservedPlayerTransportGuid` stays, for the `movement.player_update.transport_state` diagnostic. The accepted residual of a login on a moving zeppelin (no turning until the next docking), which no synth ever cured, is unchanged. `MOVEMENT_SYNTH_PATTERN.md` records the removal.

**Field report (2026-10-17):** a player mind-controlled while mounted cast Will of the Forsaken, ran at mount speed for a second and was disconnected (twice; one session's log on file). The log shows the control-regain speed reassert going out with the mounted speed still cached, the client acknowledging it 33 ms later with no server speed change in the previous nine seconds, and the server closing the connection 0.6 s after that: a mangos-family server kicks a session whose acknowledged speed exceeds its own. This entry covers the disconnect: the reassert now carries its own counter and its acknowledgement is swallowed, so the server never sees it. The second at mount speed is not this entry's: the unmounted speed reaches the victim only through the priest's acknowledgement of it, whose order is fixed separately (PR #561). The cache the reassert reads is now also fed by the broadcast speed form (MSG_MOVE_SET_RUN_SPEED for the player's own GUID), the only form a charmed player gets (`World/Client/PacketHandlers/MovementHandler.cs`, `HandleMoveUpdateSpeed`). It arrives after control is back, so it does not change the reassert at the Will itself; a later regain no longer re-sends a mounted speed the server has since corrected (2026-10-18 18:27:01: the reassert carried 7.00 after the broadcast at 18:26:40).

**Verification:** `SynthMoveCounterTests` (15, driven through the real handlers: each site writes its counter, the client's acknowledgement of each site's packet stays in the proxy, the server's own counter 0 still crosses, and a world port run through SMSG_NEW_WORLD, CMSG_WORLD_PORT_RESPONSE and the destination self create sends no SMSG_MOVE_TELEPORT and no SMSG_MOVE_SET_RUN_SPEED before or after the create, with the player on a transport, off one or unobserved at the source). 4 of the 15 are red against the previous revision of this branch, which sent both packets after the create. Field (Kronos PTR): `movement.synth_ack_swallowed` with 0xFFFFFF05 at all 21 control regains in five 2026-10-18 sessions and with 0xFFFFFF07 at three taxi landings (10-17 and 10-18); 10 world ports in a long 10-17 session with neither synth and nothing reported wrong; no unplanned disconnect in any of them. Not exercised: 0xFFFFFF06 (a flight resumed across login). The disconnect itself cannot be shown on the PTR, whose anti-cheat differs from the live realm's (per the owner): for it the proof is the log, the acknowledgement that disconnected the reporter never leaving the proxy.

## 2026-10-15 — Reply to every NoData bnet request so the client's login token closes (PR #552)

**Issue:** The bnet dispatcher sent nothing when a handler with no response parameter returned Ok. That is right for the one-way methods (ConnectionService.KeepAlive, RequestDisconnect) and wrong for methods whose response type is NoData, where the client waits for a reply: AuthenticationService.VerifyWebCredentials and PresenceService Subscribe, Unsubscribe, Update and BatchUnsubscribe returned Ok and sent nothing. The open VerifyWebCredentials token meant a client that stayed on the realm list after login, with no realm joined, hit its request timeout about 45 seconds after login and crashed; joining a realm inside that window hid it.

**Change:** `BnetServer/Services/Services/Authentication.cs`, `Presence.cs`: the five handlers declare a `NoData response` parameter, so the dispatcher's reply path sends an empty Ok and closes the token (the same reply the reference emulator sends). `BnetServer/Services/BnetServices.ServiceManager.cs`: the silent branch documents the one-way rule. One-way methods are unchanged.

**Verification:** `BnetServiceManagerResponseTests` (6): the five NoData cases fail on the unfixed handlers and pass with the fix, KeepAlive stays silent throughout, VerifyWebCredentials sends OnLogonComplete and then the Ok reply. Field (Kronos, 2026-10-15, same box and hour, auto-login, no realm joined): stock 5.2.2-beta.1 crashed the client 45 s after login on the realm list; this build kept it there past four minutes.

## 2026-10-13 — Party buff timers by provenance; known starts served across leave, return and relog (#513 part A, PR #547)

**Issue:** The 1.12 server never tells the proxy how long another unit's buff has left. For a buff first seen already running the proxy filled Duration and Remaining with the spell's full CSV value, recorded that guess as the expiry and served it again later with the Duration flag set, so a 25-minute-old Fortitude showed 30:00 after a relog, a destroy and re-create, or an out-of-range trip (#513). Next to it: a seen recast re-sent the previous application's decayed Remaining instead of the full duration, stack and charge re-emits re-sent the last values undecayed, and the out-of-range leave kept the per-slot duration cache alive so it was read before the durable map.

**Change:** `World/Client/AuraTimerProvenance.cs` (new, pure): every emitted timer is decided by a start class (Self, ObservedGo, ObservedSlot, StatsFirstSeen, StatsRelist, Restored, Unknown) and a duration source (Fixed, Local, Variable, None). A known timer carries the Duration flag with both values on every emit, including stack and charge re-emits, and is recorded with its class; an unknown timer carries no flag and no values and records nothing. `GlobalSessionData.cs`: the expiry map (`UnitAuraExpiry`) holds class-tagged records keyed by the modern spell id and carries the caster; a party member's offline edge marks them and their return shifts every record of theirs by the offline interval (the server pauses an offline member's buffs, measured in the field: 7.0 s after a 7.1 s logout, 18.3 s after 18.4 s), so the watcher's timer and the buff's caster survive the member's relog and the viewer's own buffs stay listed on the raid frame. `World/Client/PacketHandlers/UpdateHandler.cs`: the emit path decides by provenance (local finisher snapshot, warm known cache, fresh in-view application, cold slot served from the map with a 2 s expired-but-present floor, else unknown); a create drops records of spells it does not list (group members and the local player only); the out-of-range leave evicts the per-slot duration state. `World/Client/PacketHandlers/GroupHandler.cs`: out-of-view stats deltas stamp first-seen and relist starts (served for buffs of 50 s or more against a one-second start bound), bulk listings (a full state, a status-flag partial, two or more restates, a partial restating the last full list within 3 s) record nothing, cleared and swapped slots drop their record. `World/Client/PacketHandlers/SpellHandler.cs`: a seen recast restarts the timer at the full duration on the slot whose tracked caster matches the cast's caster; a recast whose duration is not knowable (a talent-modified spell or a finisher cast by someone else) sends no values and clears the record. Breadcrumbs are DebugOutput only except `aura.duration.expired_but_present`, the serve-mode failure signature.

**Verification:** `AuraTimerProvenanceTests`, `PartyDeltaClassificationTests`, `AuraExpiryMapTests` and the adapted `AuraExpiryPersistenceTests`. Field (Kronos PTR, 2026-10-12 and 2026-10-13): a seen recast restarts at full, leave and return keep the real time, both relog directions keep the time and the caster (the shift matched the server's own pause to 54 ms), a buff first seen already running shows no timer, another warrior's Battle Shout shows no timer. Field watch: any timer reaching 0 while the icon stays, any buff first seen running that shows a timer.

## 2026-10-13 — Clear the moving mask from the forced-speed acknowledgement at fear onset (#479, PR #548)

**Issue:** A player-cast fear on a proxied player in PvP left the victim standing still, or stuck in the movement held at the instant control was lost and then snapping back, while a native victim ran. At fear onset the server takes control and raises the victim's run speed; the 1.14 client acknowledges that speed change with a movement block that still carries a transient Falling bit with zero fall time and zero jump speeds plus any held direction or strafe flag, and forwarded as is that acknowledgement pinned the victim's movement state on the server for the length of the fear. Native 1.12 clients answer the same packet with flags 0.

**Change:** `World/Server/FearOnsetAckGate.cs` (new, pure) and `World/Server/PacketHandlers/MovementHandler.cs` (`HandleMoveForceSpeedChangeAck`): when the local player has no control and the acknowledgement has the onset shape (Falling, fall time 0, zero jump speeds), the modern moving mask is cleared before the legacy acknowledgement is written, so it goes out as flags 0 and fall time 0. A real fall (a running fall timer or jump speeds) and any in-control acknowledgement pass untouched. `movement.force_speed_ack.moving_mask_cleared` is DebugOutput only.

**Verification:** `FearOnsetAckGateTests` (8). Field (Kronos PTR, two boxes, warlock on warrior, 2026-10-12): the statue reproduced without the gate in the same hour; with it, fears while standing, strafing either way and mid-jump all fled (a small snap to the ground at a mid-jump onset). Not covered: a victim running forward, a fear right after a knockback, Death Coil.

## 2026-10-13 — Per-member aura slot table, complete out-of-view party buff lists (#513 part C, PR #545)

**Issue:** The 1.12 server reports an out-of-range party member's auras as slot-indexed deltas: a 32-bit positive mask and a 16-bit negative mask, one spell id per set bit, 0 for a cleared slot. The 1.14 party-state aura block has no slot index and no removal marker, and the client replaces the member's stored list with every aura-bearing state, so forwarding each delta as a standalone list shrank the member's buff list on screen to the last change until the next full state (2,038 such partials in 17 captures, median 22 s each), and a SpellId 0 entry for a cleared slot stopped an addon's buff loop early.

**Change:** `World/Client/PartyAuraSlotTable.cs` (new, pure): 48 slots per party member and per party pet (keyed by the member guid, since a pet's guid changes on every summon); a full state rebuilds the table, a partial patches the slots named by the mask bits, and the emitted list is the complete non-zero list in slot order, remapped to modern spell ids (the party path skipped the remap before), with the positive or negative flag by slot and never a SpellId 0 entry. `World/Client/PacketHandlers/GroupHandler.cs`: the four duplicated mask loops use the table; tables are pruned when a group list arrives or a group is destroyed; a pet's table resets on dismissal or a new pet guid. `World/Client/PacketHandlers/UpdateHandler.cs`: a party member or party pet leaving view (destroy or the out-of-range list) primes its table from its last in-view UNIT_FIELD_AURA fields before the field cache is dropped. Auras stays null when no aura bit is set (the #435 rule); a partial with the aura flag and empty masks keeps the list instead of wiping it.

**Verification:** `PartyAuraSlotTableTests` (10). Field (Kronos PTR, 2026-10-12): the out-of-view list stayed complete and shrank only when a buff really expired.

## 2026-10-13 — Scoreboard placement by raid membership, faction counts, in-battleground map fallback (#505, #504, PR #546)

**Issue:** A legacy scoreboard row carries a GUID and scores only, so the proxy fills Sex, Race, Class and Faction of SMSG_PVP_MATCH_STATISTICS from its player cache. On a miss it wrote Male Human Warrior and left the Faction bit false, which the stock frame draws on the Horde side, so early in a match unresolved players sat on the wrong team as Human Warriors, and both faction counts stayed at 0 (#505). After a disconnect and rejoin inside a battleground the queue-slot table was empty and the server does not re-send the status, so IsInBattleground returned false on the battleground map: battleground chat went out as party chat and the raid was filed in group slot 0 (#504). The CMSG_PVP_LOG_DATA throttle, 10 s measured from the last forward, dropped every second request of the stock frame's 5 s refresh.

**Change:** `World/Client/ScoreboardRowResolver.cs` (new, pure): a cache entry with a known race resolves the row and its faction; anything else, including a group-member entry cached with name and class but no race, is placed by raid membership (own team when the guid is self or in either group slot) with a placeholder race that agrees with the placed faction. `World/Client/PacketHandlers/BattleGroundHandler.cs`: both battleground boards use the resolver, fill PlayerCount per faction and send at most 80 rows; a never-seen queue slot ending on a battleground map clears raid slot 1; a slot ending while the character still stands on the map opens the exit window, closed by any status that names a map. `GlobalSessionData.cs` (`DecideInBattleground`, pure): a stored queue entry decides as before (map id on vanilla, battleground id on TBC); without one a battleground map counts, except in the exit window, so the home group the server restores before the teleport out is not filed as the battleground raid. `World/Server/PacketHandlers/BattlegroundHandler.cs`: throttle window 10 s to 4.9 s, which forwards every stock request and caps a misbehaving addon at about 12 per minute. `battleground.scoreboard.row_placeholder` and `battleground.in_bg.map_fallback` are DebugOutput only; `local_faction_unknown` and `rows_capped` stay always-on.

**Verification:** `ScoreboardRowResolverTests` (24) and `BattlegroundStateTests` (13), ten of them red against the old logic. Field (Kronos PTR, 2026-10-12): correct team at first paint with the placeholder race correcting within 5 s, real faction counts, every stock request forwarded, the raid re-filed on three in-battleground relogs. Pre-publish gate for the cut: a normal battleground exit with a home group, by the Leave button and by the end-of-match port-out.

## 2026-10-13 — World Server Down on a fast character switch: pre-auth send guard and stale drainer exit (#388, PR #544)

**Issue:** On a character switch the proxy placed the new WorldClient in the session slot before it connected. The previous character's quest-query drainer, which nothing stopped at logout, kept draining its backlog at about 10 per second through that slot while the TCP connect was still pending. The write failed with NotConnected and the send path's catch marked the whole connect as failed 51 to 97 ms after it started, so the login was aborted with "World Server Down"; the connection itself was healthy and went on to authenticate as an orphan. Corpus: 4 of 4 fast switches that met a live drainer failed, 0 of 516 successful switches had one.

**Change:** `World/Client/WorldClient.cs` (`SendPacket`, under the existing send lock): until the legacy handshake completes only CMSG_AUTH_SESSION may reach the socket, and only that write may decide the connect outcome; any other pre-auth send is dropped with the always-on event `c2s.dropped_before_world_auth` (with the drainer fix it should never fire, so a hit is an unexpected-edge signature). The opcode lookup runs only while the handshake is pending. `World/Server/PacketHandlers/QueryHandler.cs`: after its token wait the drainer checks that its captured GameState is still the session's; if logout replaced it, it clears the stale backlog and exits (`quest.query.bucket_drain_abandoned`, DebugOutput only). The next character re-asks what it needs.

**Verification:** `WorldConnectPreAuthGuardTests` (6, four red on the old code, no network). Field (Kronos PTR, 2026-10-12): four fast switches entered cleanly.

## 2026-10-13 — Hold the cooldown of a stealth-type aura the character logged in with (#550, PR #551)

**Issue:** Stealth, Prowl and Shadowmeld start their cooldown when the aura ends. A native server keeps that cooldown on hold from the cast and lists it in the login spell history with the on-hold flag, so the cooldown event the server sends at the cancel has an entry to start. The 1.12 login cooldown list carries only cooldowns already running, so a character who logged in with one of these auras up had no held entry: the cooldown event at the cancel had nothing to start, the button showed no sweep, and the server refused the recast for the real 10 s with no feedback. Found in the field on 2026-10-12, present on every earlier build.

**Change:** `World/Client/OnHoldCooldownsAtLogin.cs` (new, pure), `World/GameData.cs` (`CooldownStartsOnAuraRemovalSpells`: Stealth R1 to R4, Prowl R1 to R3, Shadowmeld), `World/Client/PacketHandlers/UpdateHandler.cs` (`ArmHeldCooldownsAtSelfCreate`): after the local player's create on a vanilla server, one SMSG_SPELL_COOLDOWN with the on-hold flag and no forced duration for the matching auras the create carries, so the client holds the entry with the spell's own duration until the server's cooldown event starts it. `cooldown.held_armed_at_login` is DebugOutput only.

**Verification:** `OnHoldCooldownsAtLoginTests` (4). Field (2026-10-13): the 10 s sweep shows at once after a stealthed relog.

## 2026-10-13 — Empty state-animation id on every unit and player create (#135, PR #549)

**Issue:** A stealthed character stood upright when idle; the moving sneak was already right (#14 reported the same symptom earlier). A native server writes the build's empty state-animation id on every unit and player create, the same value it writes on game objects. The proxy wrote it for game objects only (the value has been in `VersionChecker` since the 2022 object fix), so every unit and player create left the field at the client default, and the client kept a default standing animation on top of the idle it selects for a stealthed unit. The visibility flag the proxy sends for stealth was never the problem.

**Change:** `World/Server/Packets/UpdatePackets.cs` (`InitializePlaceholders`): UnitData.StateAnimID set to the build's empty id (1672 on 1.14.2, as for game objects) on unit, player and active-player creates when the create does not carry one. `VersionChecker.cs`: `GetGameObjectStateAnimId` renamed `GetEmptyStateAnimId`.

**Verification:** `UnitStateAnimPlaceholderTests` (6, two red without the unit line). Field (Kronos PTR, rogue, 2026-10-12): stock build upright, fix build crouched on the same character in the same minute, still crouched after a step and a stop; emotes, hover, mounted and swimming idles unchanged.

## 2026-10-07 — Pet action bar: opt-in lock for the command and stance buttons (JimsPlus)

**Issue:** a player dropped a pet spell onto the Attack button (or a stance button) and could
not get it back. The 1.12 server stores the pet bar per pet, but it only honours a
CMSG_PET_SET_ACTION that writes a *spell*. A write of a command (Attack/Follow/Stay) or
reaction (Aggressive/Defensive/Passive) button is silently dropped, and the 1.14 client has no
pet-command spellbook entries to drag, so once a spell displaces one of those six control
buttons it is gone for good, surviving relog and resummon. Proven with the modern packet
capture `jimsproxy-20261007-232558`: within one repair, the ability write to an ability slot
persisted while the Attack and stance writes came back on the next summon still holding the
spells that had displaced them.

**Change:** the proxy can keep those six slots correct, but only when the player opts in, so a
deliberate layout (for example a hunter who parks a fifth ability on the Attack slot) is never
touched. `GameState.PetControlLockEnabled` defaults off; with it off the proxy does nothing to
any pet bar. JimsPlus 1.2.5 adds a "Lock pet command & stance buttons" checkbox (off by
default, saved per character) and a "Reset Pet Bar" button, plus `/jp petlock` and
`/jp petreset`. The checkbox sends the JP `P\tLOCK\t<0|1>` addon sideband (the same channel as
the zone sync, both ends ours, no secure-frame hooking); JimsPlus re-asserts the saved state on
every login because the proxy flag is per session. When the lock is on,
`World/Client/PacketHandlers/PetHandler.cs` forces the control slots to their canonical buttons
on every forwarded SMSG_PET_SPELLS (`World/PetActionBar.cs` `EnforceControlSlots`: Attack/Follow/
Stay in 0-2, Aggressive/Defensive/Passive in 7-9, a spell found in one of those rescued into a
free ability slot, a healthy bar untouched), so a broken pet heals on its next summon, and
`World/Server/PacketHandlers/PetHandler.cs` refuses a CMSG_PET_SET_ACTION that would drop a
spell onto a control slot and re-sends the corrected bar. "Reset Pet Bar" / `P\tRESET` repaints
the current pet at once; turning the lock on does the same immediately. New `ActiveStates` enum
in `PetDefines.cs`; `GameState.LastPetSpells` snapshot (`PetBarLock`) holds the last forwarded
bar.

**Verification:** `PetActionBarEnforceTests` (14 cases, including the exact broken bar decoded
from the capture) cover the enforce and write-allow rules; full suite green. In-game: with the
lock on, a bar broken earlier was whole again on load and stayed whole across resummon and
relog, confirmed against the proxy's `pet.bar.control_slots_enforced` / `control_write_blocked`
events. The drag that displaces a locked button bounces back to a correct bar.

## 2026-10-06 — SMSG_SPELL_EXECUTE_LOG: read Kronos's layout instead of cmangos's

**Issue:** Ten days of logs (2026-09-26 to 10-05) held 303 `guid.legacy.unknown` warnings and 104 `combat.execute_log.parse_failed` errors, every one from `HandleSpellExecuteLog`. The handler assumed the cmangos writer: packed per-target guids, and a guid behind every summon effect. Kronos writes every per-target guid as a plain 8-byte guid (reading it as packed turned Mining, Taunt, Growl, Counterspell and dispel targets into garbage high-guids) and no payload at all for summon-family effects (Dragon's Call 13049 procs ran the reader off the end of the packet 90 times in one evening). Four case labels also carried wrong 1.12 effect ids, so Redemption and Rebirth (113 RESURRECT_NEW) were read as durability damage.

**Change:** `HermesProxy/World/Client/PacketHandlers/SpellHandler.cs`: the per-target decode moved into `ParseSpellExecuteLog` with a per-effect record-size table (1.12 ids from mangos-classic `SpellEffectDefines.h`), raw 8-byte guid reads, no payload for the summon family, and a hard stop on any effect not in the table (one deduplicated `combat.execute_log.unknown_layout` event per spell/effect per session instead of a guess). The try/catch backstop and the `parse_failed` event stay.

**Verification:** `HermesProxy.Tests/World/SpellExecuteLogParseTests.cs` drives the parser with the exact bytes from the 2026-10-05 capture (Mining on Rich Thorium Vein 175404), plus Dragon's Call, Redemption, Counterspell, Fishing, an unknown effect and a truncated record. Field check: mine a node and taunt a mob; the console shows no `[HighGuidLegacy]` warning and no `SpellExecuteLog parse failed` line.

## 2026-10-06 — Translate SMSG_ITEM_TIME_UPDATE so timed items show their countdown

**Issue:** The packet was untranslated (`packet.untranslated` on 2026-09-26, looting a Shadowforge Torch). 1.12 sends it once when a timed item lands in the bags and once per timed item at login; the vmangos sender carries the comment that the client needs it to display the remaining time even though the duration field is set. The 1.14 client uses the same packet for the same job. Every timed quest item in Classic (161 of them: Shadowforge Torch, Fresh Carcass, the Un'Goro samples, the Alterac Assault Orders, the Hallow's End masks) showed no countdown and vanished without warning.

**Change:** `HermesProxy/World/Server/Packets/ItemPackets.cs` adds the modern `ItemTimeUpdate` (packed guid, seconds; Realm connection as native). `HermesProxy/World/Client/PacketHandlers/ItemHandler.cs` adds the handler and `ParseItemTimeUpdate`; a copy that arrives before the item's create (the login copies on Kronos) is stashed and re-emitted after the create, the same rule as the #503 enchant-time stash, because the client drops a time update for a guid it has not built.

**Verification:** `HermesProxy.Tests/World/ItemTimeUpdateTests.cs`. Field: carry any timed quest item through a relog; the tooltip shows the remaining time and counts down.

## 2026-10-06 — Translate the three untranslated 1.12 combat-log packets

**Issue:** `packet.untranslated` over ten days of logs: SMSG_PROC_RESIST 64, SMSG_SPELL_OR_DAMAGE_IMMUNE 12, SMSG_SPELL_MISS_LOG 7. The cases a cast's own SMSG_SPELL_GO covers (miss, resist, immune on the cast itself) already reach the client; these three are the ones with no cast behind them. On 1.12 a periodic tick or damage shield that fully resists shows a "Resist" float and one that lands on an immune target shows "Immune" (vmangos SpellAuras periodic handlers, Unit::TriggerDamageShields); on ours the tick looked like it silently skipped. SMSG_PROC_RESIST is a proc that resisted after a melee or ranged hit and only feeds the combat log tab (Kronos sends it; cmangos defines the writer but never calls it).

**Change:** `HermesProxy/World/Server/Packets/SpellPackets.cs` adds `SpellMissLog`, `ProcResist` and `SpellOrDamageImmune` (WowPacketParser V6 CombatLogHandler layouts, shared by the 1.14 and 2.5 tables; connections as native). `HermesProxy/World/Client/PacketHandlers/SpellHandler.cs` adds the three handlers and their `Parse*` functions (cmangos Unit.cpp writers; the sizes match the Kronos captures).

**Verification:** `HermesProxy.Tests/World/CombatLogPacketTests.cs`. Field: a DoT ticking on a bubbled paladin shows "Immune"; the combat log tab shows resisted procs after a few minutes of melee.

## 2026-10-02 — Quick-start installer 1.1.2: review fixes, yes/no menus, console look

**Issue:** a code review of the installer found, among others: Update, Reconfigure and Uninstall
acted on the folder recorded in `quickstart.json`, so uninstalling a copied installation (a
common way to multibox) removed the original's `Hermes`, addon and portal line; `-Uninstall` on
an unfinished installation installed instead; OneDrive marks every synced folder as a reparse
point, so Update and Uninstall failed there and the scan skipped OneDrive folders; the window
closed at once after a successful Update, Reconfigure or Uninstall; a menu taller than the window
(or a window shrunk during a menu) crashed in Windows Terminal; an empty `latest.json` crashed
instead of falling back; keys pressed while busy answered the next menu; an in-place install
interrupted after the rename made a second backup on the next run; Uninstall and Reconfigure
needed the internet; `-CopyTo` and `-ExtractTo` could not be resumed; a client under Program
Files failed late with an unexpected error. Separately, the yes/no questions were still typed
`[Y/n]` prompts and the console output was plain text.

**Change (review fixes):** `scripts/quickstart/install.ps1`, `Install JimsProxy.cmd`:
- `Get-State` re-bases a copied or moved `quickstart.json` onto the folder it was read from
  (and drops the original's shortcut), so maintenance acts only on the selected copy. A state
  whose recorded paths lie outside its own folder is not used. Drive roots stay `X:\`, so
  `-Root C:\` acts on `C:\`.
- `-Update` and `-Reconfigure` act only on a finished installation (exit 3 otherwise);
  `-Uninstall` also removes an unfinished one; no action switch falls through to installing;
  action switches cannot be combined with `-ClientArchive`, `-ExtractTo` or `-CopyTo`.
- Links are recognised by link type (junction or symbolic link), not by the reparse-point
  attribute; `Remove-Tree` deletes bottom-up; the scan descends into OneDrive folders.
- The installer waits for a key at the end of every interactive run started from the `.cmd`
  (success, failure, `Q` or Ctrl+C) and leaves a marker file for the `.cmd`; without the marker
  (a script blocked by policy or antivirus, or damaged) the `.cmd` pauses after a failure itself.
- Menus that do not fit the window, or whose window shrinks, use numbered choices; so do
  windows narrower than 50 columns. The progress bar needs 72 columns and the summary frame 60;
  narrower windows get plain lines.
- An empty, `null` or `{}` `latest.json` is treated as unreadable (warning, fallback).
- Keys typed while the installer is busy are discarded before each menu (numbered ones too) and
  the welcome prompt.
- In-place: the state (with the backup's path) is saved before `AccountData` is copied; a copy
  interrupted before it finished is repeated on resume, a finished one never (changes made since
  are kept). Uninstall names the `Hermes-backup-<date>` it keeps (recorded from 1.1.2 on).
- Step 1 only warns about an unreachable host; installing checks again before the first copy,
  extraction or download.
- A folder that `-CopyTo` or `-ExtractTo` (or the menu) already filled is continued on the next
  run instead of refused.
- A root that cannot be written offers the copy route (or `-CopyTo`); destinations are checked
  for write access the way the installer writes (a new folder, then a file in it), so a standard
  user's `C:\Games\Kronos` is accepted. A destination on a drive that does not exist is reported
  as such.
- Interactive `-ClientDir` on a client with a `Hermes` the installer did not create offers the
  copy / in-place menu (1.1.1 stopped with exit 3); its last choice is Quit, and declining the
  in-place install returns to that menu.
- The scan does not open online-only cloud files (opening one would download it).
- The copy route waits until the game is closed (Retry / Quit; `-Yes` stops with exit 2), and a
  file that still cannot be copied stops with one instruction naming it, instead of the generic
  "run again" advice contradicting "delete the incomplete folder".
- A copy destination inside the client being copied is refused.
- The desktop shortcut is `Play Kronos.lnk` unless that name already belongs to another
  installation; then it is `Play Kronos (<installation folder>).lnk`. Uninstall deletes the
  shortcut only if it still starts that installation.

**Change (look and menus):** `scripts/quickstart/install.ps1` (1.1.2):
- `Read-YesNo` shows a Yes / No menu with the default highlighted when it runs in a console;
  redirected input keeps the typed `[Y/n]` answer and `-Yes` still accepts the defaults.
- Menus at the bottom of the window no longer draw one line low (which left a blank line under
  the question and overwrote the key hint): the menu position is measured after the hint line,
  which scrolls the window.
- Console look: title and subtitle, step headings as a dim counter and a cyan name over a thin
  rule, a green checkmark on each passed check, warnings in yellow, the failure block in red
  with its Next line in white, a `►` menu cursor, a progress bar that updates in place while a
  client is copied or extracted, and the final summary in a green frame (long paths shortened
  to fit). The log file stays plain text and keeps the progress milestones; redirected output
  stays plain lines.

`docs/QUICK-INSTALL.md`: Step 5 and Step 6 show the menus; menu examples use the `►` cursor; the
review fixes (window stays open, offline Uninstall and Reconfigure, copies, resumable
destinations, action-switch rules, exit codes).

**Verification:** scripted suites of 82 checks, all passing: a copied installation updated and
uninstalled while the original's `Hermes`, addon and portal line stayed intact; action switches
refused or uninstalling (never installing); junctions vs. OneDrive folders; `Remove-Tree` on a
tree with a read-only file and a junction; an empty manifest; in-place resume (one backup,
`AccountData` changed after the copy kept, an interrupted copy repeated, a copied installation
reporting its own backup at uninstall); offline Uninstall, offline install, and offline
`-CopyTo` / `-ExtractTo` stopping before any copy; `-CopyTo` and `-ExtractTo`
resumed by the same command; a read-only root refused, then installed via `-CopyTo`; a running
game blocks the copy (exit 2 unattended; Retry continues once it is closed); a copy destination
inside the source refused; a second installation's shortcut gets its own name, and uninstalling
leaves a shortcut that now starts another installation; a destination under `C:\` as a standard
user; an installation at a drive root (a `subst` drive) with its own shortcut name, uninstalled
with `-Root X:\` from inside another installation, which stayed intact; a state pointing at
another client refused; a missing drive; the `.cmd` pausing when the script cannot run, and not
pausing twice or after a failed `-Yes` run; a state recorded with a short (8.3) folder name
re-based onto its copy. The drive-root, `C:\` and outside-state checks were also run without these fixes
and failed there. In Windows
Terminal, driven by keypresses (screenshots checked): the window waiting after a successful
Update; Ctrl+C during an extraction keeping its messages on screen; Esc pressed twice during
Keep searching; a full install with the new look, the progress bar, the framed summary, a failure
block, the yes/no menus. In the classic console: a menu taller than the window and a window
shrunk during a menu both fall back to numbered choices; a 45-column window gets numbered menus,
no progress bar and no frame; the `-ClientDir` menu ends with Quit and returns to itself after a
declined in-place install. Redirected and `-Yes` runs unchanged.

## 2026-10-01 — Quick-start installer 1.1.1: Kronos login mirrors; guide corrections

**Issue:** `login2.twinstar-wow.com` and `login3.twinstar-wow.com` are mirrors of
`login.twinstar-wow.com` that reach the same realms, but the installer and the guides labelled them
"Kronos 2" and "Kronos 3", which reads as separate realms. The quick-start guide also named only
`Hermes\install.log` as the log, although the installer logs to `%TEMP%` until `Hermes` exists, and
said nothing about when a server change takes effect.

**Change:** `scripts/quickstart/install.ps1` (1.1.1): server menu names `Kronos mirror 2` and
`Kronos mirror 3`, as in the launcher; the `-Server` keys `kronos2` and `kronos3` are unchanged, so
existing `quickstart.json` files keep working; the `-Server` error and the header describe the
mirrors and when the installer copies or extracts a client. `docs/QUICK-INSTALL.md`: mirror labels
in the server menu and the `-Server` row, both log locations, when a server change takes effect.
`docs/MANUAL-INSTALL.md`: mirror labels and when to use one. `docs/configuration.md`: `ServerAddress`
lists the mirrors as mirrors.

**Verification:** server menu shows the mirror labels; `-Server kronos2` selects
`login2.twinstar-wow.com`; installations made with installers 1.0.0 and 1.1.0 on `kronos2` update
and reconfigure under 1.1.1 with the server kept.

## 2026-09-27 — Quick-start installer 1.1.0: client list, existing installations, welcome screen

**Issue:** first hands-on test of the installer. Clients that already had a launcher or manual
`Hermes` were listed as choices and then refused, so a valid client could not be used at all;
long paths wrapped and the list mixed usable clients with unusable ones; the typed-path option
added nothing over Browse; the installer started without saying what it would do.

**Change:** `scripts/quickstart/install.ps1`, `scripts/quickstart/README.txt`, `docs/QUICK-INSTALL.md`.
- Welcome screen before Step 1: what the installer does, the guide link, Enter to continue
  (skipped with `-Yes`). The welcome screen and `README.txt` link the jimothy.cc quick-start
  guide.
- Every menu uses arrow keys and Enter (numbered choices when input is redirected). The client
  list shows a green `√` per usable client with its folder name and a shortened path, notes
  clients that already have a `Hermes`, counts unusable clients on one dim line, and puts
  Browse, Extract a client archive, Keep searching and Quit after a blank line. The typed-path
  options are removed. Temporary folders are not scanned.
- Keep searching walks every folder on every fixed drive, with a folder counter; Esc stops it.
- Only 1.15 clients found: the installer recommends the Classic WoW Launcher, which can copy and
  patch a 1.15 client.
- A client with an existing `Hermes`: copy the client (showing the extra disk space) into a new
  folder and install there, or install in place after a warning, renaming the old `Hermes` to
  `Hermes-backup-<date>` at Step 4 and carrying its `AccountData` over. `-CopyTo` does the copy
  unattended.

**Verification:** Windows 11, PowerShell 5.1, local copies of the published archives. The
arrow-key list driven by keypresses in Windows Terminal (screenshot checked) through a full
install; the numbered fallback; copy route unattended (8.1 GB, original byte-identical, `Data`
junction copied as real files) and in-place route interactive (No returns to the list, Yes
renames at Step 4, `AccountData` carried over); Keep searching (246,373 folders in 85 s, found a
client six levels deep); only-1.15 recommendation; unattended install, reconfigure, update and
uninstall unchanged.

## 2026-09-23 — Release workflow: attach JimsProxy-QuickStart.zip to every release

**Issue:** the quick-start guide and jimothy.cc link to
`releases/latest/download/JimsProxy-QuickStart.zip`, which resolves only against the newest full
release. A release without the asset breaks that link.

**Change:** `.github/workflows/Release.yml`: the Windows build job runs
`scripts/build-quickstart.ps1` under Windows PowerShell 5.1 and uploads
`build/JimsProxy-QuickStart.zip` as an artifact; the release job already attaches every artifact
zip and lists it in `checksums-sha256.txt`. The verify job fails the release if the zip is missing
or lacks `Install JimsProxy.cmd`, `install.ps1`, `README.txt`, or `VERSION.txt` at its root. The
build step fails if `scripts/build-quickstart.ps1` is absent (it arrives with PR #532).

**Verification:** workflow YAML parsed with js-yaml; the verify check run locally against a zip
built by `scripts/build-quickstart.ps1`. First real run is the next release.

## 2026-09-22 — Quick-start bundle: installer script and build script

**Issue:** `docs/QUICK-INSTALL.md` described a one-click installer that did not exist yet, so
the only route without the launcher was the five manual steps of `docs/MANUAL-INSTALL.md`.

**Change:** scripts and docs only; no proxy code touched.
- `scripts/quickstart/`: the bundle sources. `Install JimsProxy.cmd` is the entry point and
  stops with "Extract the zip first" when opened from inside the zip; `install.ps1` is the
  six-step installer plus update, reconfigure, and uninstall; `README.txt`.
- `install.ps1` checks the client build (1.14.2.42597 only, from `.build.info` or the
  executable's version, also inside a client archive before any extraction), downloads the
  proxy archive named by `jimothy.cc/proxy/<channel>/latest.json` and verifies its published
  SHA-256, checks the archive's contents before creating `Hermes`, keeps `HermesProxy.config`
  and `AccountData` on update, and refuses a root folder whose `Hermes` it did not create
  (a launcher or manual installation). Client archives are identified by their contents, never
  by file name: the scan opens each zip larger than 1 GB and accepts it if it holds
  `.build.info` and `_classic_era_/WowClassic_ForCustomServers.exe` (entry names compared with
  forward slashes). Windows PowerShell 5.1, ASCII only, no administrator rights.
- `scripts/build-quickstart.ps1`: packs the bundle into `build/JimsProxy-QuickStart.zip`
  (files at the zip root) with a generated `VERSION.txt`, refuses non-ASCII `.ps1`/`.cmd`
  files, and prints the zip's SHA-256.
- `scripts/play.ps1`: parameters reduced to `-ProxyDir` and `-GameExe`; the portal line is
  always set, the proxy always stopped, and the ready wait fixed at 60 seconds. The wait for a
  WoW process started by a wrapper is removed (it also waited on any other running client).
- `docs/QUICK-INSTALL.md`: menus, prompts, parameters and exit codes corrected against
  `install.ps1`.

**Verification:** on Windows 11 with PowerShell 5.1, against a local server serving the
published 5.2.0 and 5.2.1-beta.4 archives (SHA-256 identical to `latest.json`) and a copy of a
1.14.2.42597 client. `play.ps1`: `play.bat -GameExe` reset a changed portal line, reached the
Kronos realm list, and on game exit stopped the proxy through the stdin handshake; a killed
game and Ctrl+C in the Play window also stopped it through the handshake. Installer:
unattended install; update 5.2.0 to 5.2.1-beta.4 left `HermesProxy.config` and `AccountData`
byte-identical and was refused while the proxy ran; reconfigure; interactive and unattended
uninstall. Archives: the scan listed an 8.1 GB client archive and a wrong-build one (not
selectable) by contents and skipped a 1.1 GB non-client zip; the client archive was extracted,
installed and played to the realm list; wrong-build, non-client and unreadable archives were
rejected before extraction; an archive with backslash entry names inside a prefix folder
installed unattended; non-empty and too-small destinations refused; Ctrl+C during extraction
(exit 6, incomplete-folder message, re-run refused). Also: no network (exit 2); an error page
in place of the proxy archive (exit 5, no `Hermes` left); a failed run resumed on the next run.
Not yet run against the live jimothy.cc.

## 2026-09-22 — Installation guides, configuration reference, and play scripts

**Issue:** the README offered only the launcher. Running the proxy by hand had no documentation
beyond `dotnet publish` (#492 and #495 were reverted for placement, not content), there was no
manual equivalent of the launcher's Play sequence, and `verify-checksums.*` pointed at
`Xian55/HermesProxy`.

**Change:** docs and scripts only; no proxy code.
- `README.md`: an Installation section with three routes (the launcher at jimothy.cc/install,
  the quick-start bundle, manual install) and a current feature list.
- `docs/MANUAL-INSTALL.md`: install and run without the launcher on Windows, with the exact
  PowerShell commands; Linux and macOS appendix (community-supported, built from source);
  troubleshooting; reference.
- `docs/QUICK-INSTALL.md`: the quick-start bundle's installer, prompts, parameters and exit codes.
- `docs/configuration.md`: all 40 keys the proxy reads (restores #495).
- `scripts/play.ps1` + `play.bat` (Windows) and `scripts/play.sh` (Linux, macOS): port check,
  portal line, start the proxy, wait for `Starting WorldSocket service`, start the game, then stop
  the proxy through the stdin shutdown handshake so the JSONL log is flushed.
- `scripts/verify-checksums.*`: repository corrected to `jameopotato/jimsproxy`.

**Verification:** configuration keys checked against `Settings.cs` (40/40) and the shipped
`HermesProxy.config` (19/19). Download facts (file name, archive layout, `latest.json` hash,
TLS 1.2, progress-bar cost) confirmed against jimothy.cc from Windows PowerShell 5.1. `play.sh`
run on Linux against a stand-in proxy that mirrors the real startup lines and shutdown
handshake: normal session, port in use, startup failure, detached game command, missing config,
SIGTERM, Ctrl+C. `play.ps1` is verified on Windows in the quick-start bundle entry. Relative
links and anchors checked.

---

## 2026-09-18 — SMSG_FEATURE_SYSTEM_STATUS: leave the RaceClassExpansionLevels list absent instead of sending an empty one (Linux client crash at world entry)

**Issue:** a player on Linux reported the 1.14.2 client crashing at world entry on the proxy, 6 of 6
runs, and 0 of 4 runs with one bit cleared. `SMSG_FEATURE_SYSTEM_STATUS` carries an optional
`RaceClassExpansionLevels` list behind a has-bit (`WriteBit(RaceClassExpansionLevels != null)`). The
proxy never fills the list, and upstream shipped the field null for years, so the bit was clear.
Xian55's nullable sweep (97e431a1, 2026-04-02, inherited in the 04-18 rebase) defaulted the field to
`new()`, so every v5 build has sent the bit set with a count of 0. The Windows client tolerates that
(the reporter's theory, not measured: the parse reads its own stack and usually corrupts silently);
the Linux client faults on it.

**Change:** `World/Server/Packets/SystemPackets.cs` — `RaceClassExpansionLevels` is `List<byte>?` with
a null default, the pre-sweep shape. A per-class audit of every `WriteBit(x != null)` in the server
packets found no other has-bit field left with a non-null default; `PartyMemberPartialState.Auras`
and `PartyMemberPetStats.Auras`, which the same sweep also changed, were restored to null by #435
(the `= new()` on `PartyMemberFullState.Auras` is correct: that writer has no has-bit). Rule for the
codebase: a field that feeds a `WriteBit(x != null)` is a protocol signal and stays `T?` with a null
default, never `= new()`.

**Verification:** `HermesProxy.Tests/World/FeatureSystemStatusTests.cs` (the default field is null;
the default packet is 4 bytes shorter than one with an empty list and 7 shorter than one with three
entries, so no count is written). Reporter, on v5.2.0 plus this line, Linux: the fixed build enters
the world and plays normally with everything else unchanged. Windows: the bit-clear shape is what
upstream HermesProxy sent to the same client from 2022 until the sweep.

---

## 2026-09-17 — Send SMSG_SPELL_PREPARE on the instance connection, like the rest of the cast lifecycle (#528)

**Issue:** the looping cast sound, held casting pose and stuck action button (#394) were a stranded
duplicate cast object on the client. `SMSG_SPELL_PREPARE` declared no connection type, so the
one-argument `ServerPacket` constructor gave it `ConnectionType.Realm` and the client-bound send path
routed every on-GCD cast's prepare down the realm socket while its `SMSG_SPELL_START`, `SMSG_SPELL_GO`
and `SMSG_CAST_FAILED` went down the instance socket. Two TCP connections carry no ordering between
them, and the client decodes both into one shared event queue, so a START could be handled before the
prepare's re-key had written the server id onto the press object; the START's lookup then missed it,
minted a second object under the same id and hung the wind-up kit on it; the GO later resolved and
freed the press object and the duplicate stranded with its kit. TrinityCore declares all of these on
`CONNECTION_TYPE_INSTANCE`, which is why a native realm never produces it. Off-GCD and special-slot
presses already sent their prepare on the receiving (instance) socket and have never stranded; every
specimen on record came from the on-GCD population routed by the declaration. Inherited from upstream's
original client-casting commit.

**Change:** `World/Server/Packets/SpellPackets.cs` — `SpellPrepare` passes `ConnectionType.Instance`.
The spell-visual cancels stay on instance (native puts them on realm) because the #525 kit cancel is
emitted immediately before the GO and depends on arriving first; `SMSG_CANCEL_AUTO_REPEAT` stays on
realm, as native. A prepare now shares its START's path through the login-eviction hold, the
pending-uninstanced queue and the instance-socket wait. Follow-up audit, not this change: three of the
four threat packets still default to realm where native uses instance (the fourth, ThreatClear, is
realm natively too).

**Verification:** `HermesProxy.Tests/World/CastLifecycleConnectionTests.cs` (3: prepare on instance;
every cast-lifecycle packet on one connection; the kit cancel on the GO's connection); suite
1128/1128. Seen live with the in-process harness on both builds, solo: on the stock build every
PREPARE coincided with a 34-byte arrival on the realm socket and a 105-byte arrival on the instance
socket, 7/7 casts; on this branch every PREPARE coincided with a 139-byte arrival on the instance
socket and the realm socket carried no prepare-sized arrival all session, 5/5. In-game on the branch:
68 casts across a session with world transitions and 40 across a regression pass, zero prepares queued
or delayed, zero stranded objects. No reproduction exists; verification in the field is the absence of
recurring stuck action buttons across group play, judged against #525, which releases the sound and
pose and leaves the button.

---

## 2026-09-14 — Echo the requested attachment id on a rejected mail take so the 1.14 client releases the slot (#527)

**Issue:** #508. Bags full, open a mail with an item attachment, take it: rejected with "Inventory is
full", correctly. Free a bag slot and take again: nothing happens, no message, no packet, and the
attachment stays greyed out for the rest of the world session. The 1.12 server writes the error path of
`SMSG_SEND_MAIL_RESULT` as `[mailId][MAIL_ITEM_TAKEN][MAIL_ERR_EQUIP_ERROR][equipError]` with no item
guid or count, so the proxy forwarded the modern `SMSG_MAIL_COMMAND_RESULT` with `AttachID = 0`. The
1.14 client keys the attachment's pending take on that id; a result for slot 0 never releases slot 1,
so every later click is a silent client-side no-op until the world session ends. Stock capture
2026-09-14 09:09: one `CMSG_MAIL_TAKE_ITEM`, the InvFull result with attach id 0, a
`CMSG_DESTROY_ITEM`, then no further take until logout.

**Change:** `World/Server/PacketHandlers/MailHandler.cs` — when `CMSG_MAIL_TAKE_ITEM` is forwarded,
remember the slot the client asked for (always 1 pre-TBC) per mail id. `World/Client/PacketHandlers/
MailHandler.cs` — on any item-taken result that arrives without an attachment id, put the remembered
slot back, falling back to slot 1 on vanilla; the record is consumed by its result, and one whose
result never arrives lives only until the session data is rebuilt (bounded by distinct mail ids); the
success path is unchanged. The result parse is split into
`WorldClient.ParseMailCommandResult` so the legacy byte layouts can be driven through it in tests.
`GlobalSessionData.cs` — `PendingMailTakeAttachId`, a `ConcurrentDictionary` like the other
cross-thread session maps (written on the client-socket thread, consumed on the world-client thread).
On a 1.12 server the recorded slot is always 1 and the vanilla fallback yields the same value, so on
Kronos the fallback is the fix; the map changes the result only on a TBC-or-later legacy server.
The idea is from Novivy's fork (fe9adaca, 2026-05-17); it was never in this lineage.

**Verification:** `HermesProxy.Tests/World/MailTakeItemAttachIdTests.cs` (6: bag-full echo, vanilla
fallback with no record, untouched success path, record consumption on both outcomes, money-take
scope guard; four red on the unfixed code); suite 1113/1113. Fix build, same recipe, 2026-09-14 09:08:
the InvFull result carries attach id 1, the client retries twice, an item is mailed away, the take
succeeds. Both session logs re-read at review: one take in the stock log, four in the fix log.

---

## 2026-09-13 — Cast-id breadcrumbs: name the object an Esc press cancels (#394 looping cast, Mirasu)

**Issue:** a looping cast leaves a stale cast object on the client, and the only trace of it in a
JSONL is the `CMSG_CANCEL_CAST` the player sends when they press Escape on it. The cancel handler
logged nothing, so a reporter's log only gave the packet size, which narrows the id to a family
(press id, server id, sequenced GO id) but never names the spell or the object. Warlock session
`jimsproxy-20260911-183649.jsonl` (Kronos, refire on): ten Escape presses that hit no live cast,
spread over four loop moments, none attributable to a spell.

**Change:** `World/Server/PacketHandlers/SpellHandler.cs` — `HandleCancelCast` emits
`spell.cancel_cast` with the spell id, the full cast id, and whether a pending press still owns
that id (`pending_match` = `client_id` / `server_id` / null, via the new
`GameSessionData.FindPendingCastByCastId`). Ungated, one line per Escape, like its siblings
`spell.cancel_channelling` and `spell.cancel_aura`. `World/Server/WorldSocket.cs` — at the send
choke point, DebugOutput on, every local-player `SMSG_SPELL_PREPARE` (client id to server id),
`SMSG_SPELL_START`, `SMSG_SPELL_GO`, `SMSG_CAST_FAILED` and `SMSG_SPELL_FAILURE` emits `cast.wire`
with the cast id exactly as written to the wire (`World/CastIdBreadcrumbs.cs`). Together an Escape
press in a log points at the exact cast and says whether its id ever matched anything we sent.
No behaviour change. Review notes: the shipped config has DebugOutput off, so a reporter's log
carries the Escape line only; the wire trail needs DebugOutput on. Ids are written in the record
form every other cast event uses (`cast_id`) with a fixed-width hex twin (`cast_id_hex`), and the
pending lookup walks the cast queues under `PendingCastsLock` like every other read walk, so a
rebuild in flight on the other thread cannot make a live press read as absent.

**Verification:** `HermesProxy.Tests/World/CastIdBreadcrumbsTests.cs` (6 tests: hex format,
per-packet payloads, local-caster gating, pending lookup across all six slots); suite 1081/1081.

---

## 2026-09-11 — Cancel a local cast's wind-up kit right before its SPELL_GO (#525)

**Issue:** the looping cast sound and held casting pose (#394). Every loop cast on record is a
clean START and GO pair on the wire; the client's GO handler fails to resolve the cast object
that holds the wind-up (an exact key probe landing on a key-matching hash node with the wrong or
missing object, client RE rounds 9 to 22), so the held precast sound and pose are never released.
A second GO on the same id (the `RefireSpellGo` opt-in) probes the same key and finds the same
wrong occupant: in the reporter's 92-minute warlock session of 2026-09-11 the refire fired on all
730 local GOs and Life Tap and Shadow Bolt still looped, the second refire-on loop on record.

**Change:** `HermesProxy/Configuration/Settings.cs` — `CancelWindupKitOnGo`, default on, `false`
restores the stock GO. `HermesProxy/World/Client/PacketHandlers/SpellHandler.cs` — in
`HandleSpellGo`, on the two branches that complete a cast the client was started on (the pending
dequeue, and the orphan-recovery branch that stamps a GO from the forwarded-START FIFO, keyed on
the parser-resolved visual) and only for non-channeled spells, send `SMSG_CANCEL_SPELL_VISUAL_KIT`
for the caster and each wind-up kit of the spell's visual immediately before the GO
(`SendWindupKitCancels`; the deferred form-exit path included).
The client's handler for that packet walks the caster's own display effects by kit id and runs its
normal release on each, sound stop included, without needing the cast object. `HermesProxy/
GameData.cs` and `HermesProxy/CSV/SpellVisualWindupKits1.csv` — the table (791 visuals, 176 kits),
generated by `scripts/gen-windup-kits.py` from SpellVisualEvent (the caster kit from start event 1
to end event 2, target type 1, kits reused under any other event pair excluded). Holy heals,
Shield, Renew, Inner Fire, Holy Light and Flash of Light resolve to kit 99; Shadow Bolt,
Corruption and Mind Blast to 114; Life Tap, Shadow Word: Pain, Fear and the curses to 217;
Immolate and Holy Fire to 60; Fireball to 30. Sunder Armor, Battle Shout and the potions have no
wind-up kit and get no cancel. Known collateral: the kit's pose and model end one frame early; a
co-active effect from another visual that shares the kit id can be released early (cosmetic,
self-recovering). The stranded cast object is untouched, so a loop that would have happened can
still leave the action button lit until relog (the button is #517's fix). Every send is logged
under DebugOutput as `cast.windup_kit_cancel`.

**Verification:** `WindupKitCancelTests` (26: the decision seam, the table, the orphan-branch key and
the packet writer). Suite 1095/1095 at the PR, 1101/1101 with the review commit.
Under the in-process cast-object harness on the PTR: 40 of 40 and then 46 of 46 pressed holy GOs
cancelled in the same tick, every sound-owning held effect on the caster's display carried kit 99,
released and collected at the GO, nothing cut short; live realm, 86 minutes: 272 of 272 table-kit
GOs covered (kits 99, 60, 114, 217), 0 strays. The RE's round-22 ship check rated the cancel
memory-safe (display-confined, the client's own retire path, no cast-side state, safe between a
same-flush START and GO, mounted-visual bit inert). No loop occurred under the lever in those
runs; the refire-on warlock reporter is the first field test.

---

## 2026-09-11 — Forward SMSG_FEIGN_DEATH_RESISTED so a resisted Feign Death is reported (#522, Mirasu)

**Issue:** a creature in combat with the player can resist Feign Death. The server then keeps the
aura, so the button greys for the cooldown, but never sets the dead flags, and the only word the
client gets is `SMSG_FEIGN_DEATH_RESISTED`. The proxy had no handler for that opcode (it logged as
`packet.untranslated`), so on a resist the player saw a greyed button and nothing else: no pose, no
message, no way to tell a resist from a failed cast. Kronos, hunter at a target dummy
(`jimsproxy-20260911-102024.jsonl`): two normal feigns with the dead dynamic flag forwarded, then
a third press after idling in combat that arrived as the resist packet with no flag change.

**Change:** `World/Client/PacketHandlers/SpellHandler.cs` — `HandleFeignDeathResisted`, a
passthrough that sends the new `FeignDeathResisted` server packet (`World/Server/Packets/
SpellPackets.cs`); both the legacy and the modern packet are empty (legacy opcode 0x2B4, modern
0x273C in the 42597 table). One `spell.feign_death_resisted` event marks it in the log.

**Verification:** field-tested on Kronos: the resist now shows the client's "Feign Death resisted"
text and normal feigns are unchanged. Review: opcode present in every legacy table and in the modern
table for 42597, empty-packet shape matches the existing empty packets, clean merge. 1075/1075.

---

## 2026-09-11 — JimsPlus: the ApiCompat shims are opt-in (off by default)

**Issue:** the shims shipped in v5.2.1-beta.2 on by default (#507) and one of them tainted the
action-bar paging for every stance and form user in combat (#520). Most players run no addon that
needs the modern APIs, so a default-on compatibility layer exposes everyone to that class of risk
for the benefit of a few.

**Change:** `Addons/JimsPlus/Core.lua` — `apiCompat` defaults to `false`, with a one-time reset:
1.2.3 wrote `apiCompat = true` into every SavedVariables on first load without the player choosing
it, so the defaults are re-applied once (`apiCompatDefaultsVersion = 2`) and the player's own
choice sticks from then on. `ApiCompat.lua` installs only when the option is explicitly on;
`Options.lua` reflects the same and the tooltip says the option is off by default. Owner's call
(2026-09-11). Players who need the shims (WeakAuras packs or addons written for newer clients)
turn on "Modern addon API shims" in the JimsPlus options and /reload.

**Verification:** Lua 5.1 parse of the three changed files against the beta baseline; the option
round-trip is part of the beta.3 in-game pass.

---

## 2026-09-10 — ApiCompat: nil-guard the shim assignments so existing bar functions are never re-written (#520, Mirasu)

**Issue:** on v5.2.1-beta.2 a warrior changing stance in combat no longer got the main bar paged; the
buttons stayed on the previous stance's page (reported by Drek, default action bars). Any class with
a bonus bar was affected (stances, druid forms, Shadowform). `ApiCompat.lua`'s vehicle block wrote
every name with `X = X or stub`; the `or` protects the value, not the write, so the assignment ran
whether or not `X` existed, and a global written by addon code is tainted regardless of the value
stored. Two of those names exist on 1.14.2 and are read by secure Blizzard code on every bonus-bar
update (`ActionBarController_UpdateAll` calls `HasTempShapeshiftActionBar` and
`GetTempShapeshiftBarIndex`); after the re-assignment that path ran tainted and its protected
`actionpage` attribute write was refused in combat (`ADDON_ACTION_BLOCKED` naming JimsPlus at
`ActionBarController.lua:93`). Out of combat the tainted path still paged, which is why it was
missed. Workaround on beta.2 was unticking "Modern addon API shims".

**Change:** `Addons/JimsPlus/ApiCompat.lua` — the eighteen vehicle-API names are now assigned only
when the global is nil (`if X == nil then X = stub end`), so a function the client provides is never
written. The other three shim blocks were already guarded that way. No behaviour change for any name
that is actually missing. JimsPlus 1.2.4.

**Verification:** reproduced on a warrior with default bars, shims enabled, before and after on the
same character in one session: stance change in combat pages the bar and no `ADDON_ACTION_BLOCKED`
from JimsPlus. Both file versions parse as Lua 5.1. HermesCompat upstream uses the same idiom and
has the same bug, so running it alongside still taints.

---

## 2026-09-08 — Answer a never-re-keyed rejected press on its client cast id, no SpellPrepare (#517)

**Issue:** a press the server rejects before it STARTs was answered with `SMSG_SPELL_PREPARE`
(client cast id to server cast id) followed by `SMSG_CAST_FAILED` on the server id. On the 1.14.2
client that re-key leaves the press's cast object pinned in its casting state with the action
button lit until relog: the client's CAST_FAILED lookup on the server id misses the re-keyed object
and tears down a transient stub instead (client RE, round 15). Caught live three times on the
Kronos PTR under the in-process cast-object harness (Heal rank 4, Flash Heal), about one rejected
heal-spam frame in ten; the same rejected-press shape is routine on a warrior (Sunder Armor
`UnitNotInfront` / `NotReady`), so it may cover some of the Sunder and Battle Shout button sticks
(#498 stays open: its sticks self-clear, which is not the pinned shape seen here; #497's mount stick
is a started cast after dismount and is unaffected). The stuck button is a distinct outcome from
the looping cast sound (#394): the object never started, so it carries no wind-up effects.

**Change:** `GlobalSessionData.cs` — `ClientCastRequest.PrepareSentToClient` (`HasStarted ||
HasSentPrepare`), `FailureCastId` (the server id once a PREPARE went out, else the client id) and
`NeedsPrepareBeforeFailure` (only an off-GCD press re-keyed at forward time and never started
repeats its PREPARE). Every emitter that fails a pending press reads them: `WorldSocket.
SendCastRequestFailed` (`Server/PacketHandlers/SpellHandler.cs`; a never-re-keyed non-pet request
goes to `SendCastFailedWithoutPrepare` with the caller's reason), the `SMSG_CAST_FAILED` handler
(`Client/PacketHandlers/SpellHandler.cs`; the dup PREPARE is built only for the off-GCD shape, the
#491 held item then carries just the CastFailed), and, added at review, the destroy eviction and
the watchdog eviction (`GlobalSessionData.EvictPendingCastsForDestroyedTarget` /
`RunWatchdogEviction`), which used the same PREPARE-then-server-id shape for never-started presses.
The special-slot accept (Shoot / next-melee) now records its forward-time PREPARE in
`HasSentPrepare` so the rule is complete for those requests too. Unchanged: started casts (re-keyed
at START, failures keep the server id and the FIFO-pinned id), off-GCD presses, pets, the
special-slot failure handler. Side change: a movement-cancelled never-started press, previously
answered on the server id with no PREPARE, now carries the client id the client actually holds.

**Verification:** `RejectedPressFailureShapeTests` (8 cases) pins the rule for every state the
emitters see. Field A/B on the Kronos PTR, same character, same play, same harness: 3 stuck
buttons in 28 rejected never-started presses (9 min) before; 0 in 197 (6 min, priest heal spam plus
warrior Sunder, Bloodthirst, Heroic Strike spam) with the fix, every rejection on the client id
with no PREPARE. The eviction emitters are covered by the same rule but were not exercised in that
run; field gate on the next beta.

---

## 2026-09-07 — Lock talent spells at the respec confirm so a lagged press can't reach the server after the wipe (#515, Mirasu)

**Issue:** a player respecced during a lag spike, pressed Shadowform while the spellbook was still
draining, and got the Kronos "Spell not in player book" kick and ban (since lifted). The
cast-block-unknown-spells guard (#185) is reactive: it drops a spell from `CurrentPlayerKnownSpells`
only when the server's removal packet reaches the proxy, while the server wipes every talent spell the
instant it processes `MSG_TALENT_WIPE_CONFIRM`. Between the confirm leaving and the removal burst
arriving there is a full round trip in which a lingering action-bar press is forwarded for a spell the
server no longer has. A native 1.12 client has the same race.

**Change:** `GlobalSessionData.cs` — a speculative lock armed at `CMSG_CONFIRM_RESPEC_WIPE`
(`ArmRespecCastLock` / `CollectRespecLockSpells`): every known spell that is, or descends by rank
chain from, a talent spell of the player's class is locked, using a new
`GameData.TalentSpellClassMask` (Talent.dbc ClassMask, from the same `TalentSpellRanks.csv`). That
catches the talent itself and the trainer-bought higher ranks the server unlearns with it.
`World/Server/PacketHandlers/SpellHandler.cs` — `HandleCastSpell` rejects a locked press locally with
the guard's own `NotKnown` CastFailed (client cast id, no PREPARE), and `ForwardHeldGcdCast` re-runs
both the known-set check and the lock at release, since a press parked for the GCD or a cast time can
outlive a respec. Release: each real removal (`SMSG_UNLEARNED_SPELLS` / `SMSG_SEND_UNLEARN_SPELLS`)
releases its spell; a `MSG_QUERY_NEXT_MAIL_TIME` queued right behind the confirm is processed in
order on the server, so its reply fences the wipe (success or silent rejection) and stands down
whatever the server kept, matched by ordinal so a reply to the client's own query cannot stand the
lock down early; the "no talents" wipe-confirm reply and `SMSG_BUY_FAILED` clear it; a fresh spellbook
clears it; a 120 s timeout is a backstop for a lost fence only. The known-set mirror is never
speculatively mutated. Diags: `spell.cast.blocked_respec_pending`, `spell.cast.blocked_at_held_release`
and `spell.respec_lock.expired` unconditional; `spell.respec_lock.armed` / `drained` / `cleared`
DebugOutput-gated (review housekeeping).

**Verification:** real respec on a paladin on Kronos (`jimsproxy-20260907-141942`): 28 locked, exactly
28 `SMSG_UNLEARNED_SPELLS`, drained, the untalent visual, then the fence reply, all within one 172 ms
round trip; the locked set equalled the server's wipe set. `RespecCastLockTests` (17 cases); suite
978/978 on the branch.

---

## 2026-09-06 — Fishing: keep the new channel open when the previous bobber's timeout ends it (#510, Mirasu)

**Issue:** recasting fishing while the previous bobber still exists makes mangos-family servers run
the old bobber's timeout against whatever channel is current: the server ends the NEW channel about
100 ms after it opened (a trailing `MSG_CHANNEL_UPDATE(0)` behind the new `MSG_CHANNEL_START`) while
the new bobber floats out its full lifetime. The same server tick clears `UNIT_CHANNEL_SPELL` and
`UNIT_FIELD_CHANNEL_OBJECT`, so the 1.14 client drops the fishing pose, refuses the bobber and refuses
a recast until it expires; every recast from then on repeats the race.

**Change:** `World/Client/PacketHandlers/SpellHandler.cs`, `World/Client/WorldClient.cs`,
`GlobalSessionData.cs`, `World/GameData.cs`, client/server `GameObjectHandler.cs`,
`World/Client/PacketHandlers/UpdateHandler.cs`, `World/Server/PacketHandlers/SpellHandler.cs` —
a packet-anchored guard, fishing spells only. Armed iff the player's previous bobber is still in the
object cache at the new `MSG_CHANNEL_START` (own bobber tracked on its create block); the zero-update
is held and dropped only when that bobber's `SMSG_DESTROY_OBJECT` or `SMSG_FISH_NOT_HOOKED` lands in
the same read pass, and a socket drain releases it as genuine (same drain rule as the #450 preempt
attack stop). After a drop the player's channel spell/object fields are re-asserted to the new
bobber, and the new bobber's `SMSG_DESTROY_OBJECT` (catch looted, fish escaped, timed out) ends the
client's channel with a synthesized zero-update. `CMSG_CAST_SPELL` now records a channel-break
action. Diags: `spell.channel.stale_zero_update_dropped` (DebugOutput-gated);
`spell.channel.zero_update_released_at_drain` logs unconditionally.

**Verification:** author's in-game passes on the packet-anchored guard plus the field re-assert
(recast with the old bobber up: pose kept, bite and loot on the new bobber); suite 986/986 on the
branch (`ChannelStaleZeroUpdateTests`).

---

## 2026-09-01 — Map exploration no longer wipes on every new discovery (#511, Mirasu)

**Issue:** each newly discovered subzone darkened a chunk of previously explored world map
until relog. Two legacy 32-bit `PLAYER_EXPLORED_ZONES` fields pack into one modern 64-bit
element and the modern update builder always writes the whole element; a mid-session discovery
dirties exactly ONE legacy field, and `StoreObjectUpdateInternal` composed the untouched half
from the outgoing `ObjectUpdate` being staged (a fresh object per values block, so always empty
there), writing 32 zone bits as zero. The 2026-05-01 fix (`cfe445b0`) only corrected the
parity asymmetry and left that null source in place, so the wipe survived for both parities.

**Change:** `World/Client/PacketHandlers/UpdateHandler.cs`: new `TranslateExploredZones`
composes each 64-bit element from BOTH 32-bit halves out of the cumulative legacy field dict.
On the values path `ReadValuesUpdateBlock` merges every update into the session's cached fields
in place (`ObjectCacheLegacy`, seeded at create), so that dict always holds the latest value of
both halves. A field the server never sent is genuinely unexplored (zero at create is omitted
from the mask); untouched pairs stay null so the builder does not resend full exploration
state on every update. No diagnostics added.

**Verification:** 6 tests (`ExploredZonesTranslationTests`): partial even/odd updates preserve
the cached half, full-pair composition, unmasked pairs stay null, a missing partner composes as
unexplored, multiple pairs in one update. Author-verified in-game on Kronos V (three mid-session
discoveries with the map intact, held across a relog). Review 2026-09-05: values-path dict
identity traced end to end; suite 967/967 on the PR head.

---

## 2026-08-29 — Cure the post-Charge stuck-strafe latch (orphaned pending-strafe flag)

**Issue:** after a Charge the character sometimes came out of the spline stuck strafing —
transmitted in every movement packet, so server-visible — until a strafe key was pressed;
forward, backward and turn keys could not clear it. Wire-proven mechanism (.pkt movement-flag
decode over 4 sessions / 83 charges): the 1.14.2 client queues a strafe key pressed mid-air
during a forward-held jump as `PendingStrafeLeft/Right` instead of applying it; when the Charge
spline hijacks the fall, the key release mid-spline is swallowed without clearing the pend, and
the spline-exit landing applies the stale pend as a real strafe flag with no key behind it. A
pending strafe start in the `CMSG_MOVE_CHANGE_TRANSPORT` the client emits at charge GO appeared
on exactly the latching charges (3/3 field latches + 2/2 deliberate reproductions).

**Change:** `World/Client/ChargePendLatchCure.cs` (new, pure decision logic): arm predicate
(pending strafe starts only), fire predicate (armed pend's real bit set with the pend bit gone,
i.e. the orphan observed), 3 s arm TTL, synth counters 0xFFFFFF03/04 inside the established
`IsSynthCounter` swallow range. `Server/PacketHandlers/MovementHandler.cs`: arm inside the
existing CHANGE_TRANSPORT drop (`pend_latch_armed` added to that always-on event for wild
frequency); fire at the top of `HandlePlayerMove` on the first client packet showing the pend
applied — a synthetic SMSG_MOVE_ROOT + SMSG_MOVE_UNROOT pulse to the client (corpus-proven: a
force-root wipes all client movement flags and makes the client emit the matching stop opcodes,
which forward and correct the server's view too; a force-unroot rebuilds flags from physical
key state, so a genuinely held key resumes same-frame — safe in both worlds); dedicated ack
branch in `HandleMoveForceAck2` swallows both acks. `Client/PacketHandlers/MovementHandler.cs`:
a real self force-root between arm and fire disarms. Kronos's charge-bracketing spline
root/unroot addresses the charge TARGET, never the charging player, so no server anchor exists
and the cure fires on the orphan's own appearance. Config kill switch `ChargePendLatchCure`
(default true) gates the pulse only. Diagnostics `charge.pend_latch.cure_sent` /
`charge.pend_latch.cure_acked` are DebugOutput-gated (review 2026-09-05).

**Verification:** 24 unit tests (`ChargePendLatchCureTests`) pin the arm/fire predicates
against the verbatim wire shapes of every specimen plus the counter-range invariants (cure acks
can never reach the legacy server); suite 985/985. Field-verified 2026-08-29, 5 recipe attempts:
2 armed → 2 cures → 0 latches, both ROOT acks returned `client_flags=Root` only (the orphaned
strafe wiped), same-frame ROOT→UNROOT applied in order, cure within ~100 ms of touchdown, no
false-positive fires anywhere in the session.

---

## 2026-08-28 — Re-emit pre-create enchant time pushes after the item create (temp-enchant 0s, round 2)

**Issue:** the sharpening-stone "flashing 0s" buff recurred on 5.2.1-beta.1
(`jimsproxy-20260828-104459.jsonl`) despite the 2026-08-14 stash-and-inject fix (#473). Decoding
the modern .pkt (`modern_42597_1787939107.pkt`) disproved #473's mechanism: the client's
weapon-buff countdown is driven **only** by `SMSG_ITEM_ENCHANT_TIME_UPDATE` — the create block's
enchantment duration field is a stale save-time snapshot that no client generation reads for the
timer (the bad login's create carried 1,440,292 ms ≈ 24 min in the field and the client still
rendered flashing 0s). #473's inject never fired in any field log; every "working" login worked
because Kronos happens to send the push 1–5× per login and one usually lands after the creates.
The 10:45 login got exactly one push, pre-create — the stash swallowed it and the client never
received any enchant timer. This matches server canon: cmangos-classic, vmangos, and TrinityCore
master all send enchant durations from `SendInitialPacketsAfterAddToMap` with the comment
"must be after add to map" — the post-create requirement is client-imposed and predates 1.14.

**Change:** `World/Client/PacketHandlers/UpdateHandler.cs` — the item-create consume site no
longer writes the create's duration field; it arms a re-emit
(`GameSessionData.ArmEnchantTimeReemit`), and `HandleUpdateObject` flushes armed re-emits as
modern `ItemEnchantTimeUpdate` packets (whole seconds, matching canon `leftduration / 1000`)
right after the update packet carrying the create — replicating the servers' own ordering at the
proxy layer. `GlobalSessionData.cs` — `PendingEnchantTimeReemits` + arm/take (grab-and-clear;
sub-second remainders dropped: 0 is both the broken display value and the client's removal
signal). Removed the now-dead `ShouldInjectEnchantDuration` gate. The pre-create stash, decay
tracking, and the forward path for post-create pushes are unchanged. Diags (DebugOutput-gated):
`enchant.duration.reemitted_post_create` joins `enchant.duration.stashed_precreate`.

**Verification:** red-first — 6 new arm/take tests failed on throwing stubs, green after
implementation; suite 962/962. Field gate: relogin with an active stone on a login where Kronos's
only push lands pre-create → expect `stashed_precreate` + `reemitted_post_create` and a real
countdown (per-login coin flip on Kronos's send pattern, may need several relogs; any login
showing stash events without a wrong display is a pass for that login).

---

## 2026-08-22 — Repair the Release workflow (Windows-only) so releases carry assets

**Issue:** `.github/workflows/Release.yml` already builds and attaches packaged binaries plus
checksums — but it had **failed every one of its 10 runs** and had not run at all since
2026-05-20. That is why every release, including v5.1.9, all four v5.2.0 betas and v5.2.0 itself,
shipped with **zero assets** and had to be cut by hand. Two causes, both from inheriting the
workflow unchanged across the fork:

1. **Binary name.** `HermesProxy.csproj` sets `<AssemblyName>JimsProxy</AssemblyName>`, so publish
   emits `JimsProxy.exe`. The workflow still referenced `publish/HermesProxy` when marking the
   binary executable, in the MacOS `lipo` step, and in the verify step's smoke run. `chmod` on a
   non-existent file exits non-zero, killing the Ubuntu leg first and letting fail-fast cancel
   Windows and MacOS — exactly the job pattern in the final run.
2. **RuntimeIdentifier conflict.** `HermesProxy.csproj` pins
   `<RuntimeIdentifier>win-x64</RuntimeIdentifier>` whenever `UsePublishBuildSettings` is set,
   which all three matrix legs passed. The Ubuntu leg (`--use-current-runtime`) and the MacOS leg
   (`--runtime osx-arm64`) were each fighting a csproj hardcoded to Windows.

Run logs are past GitHub's retention (HTTP 410), so the diagnosis is from source rather than logs.

**Change:** `.github/workflows/Release.yml` — dropped the Ubuntu and MacOS matrix legs and made
`build` a single `windows-latest` job. JimsProxy is a Windows-only fork (csproj pins `win-x64`,
the launcher is Windows-only, and `WowClassic_ForCustomServers.exe` exists only on Windows), so
those legs could never have produced a usable artifact. Publish now writes straight to `-o publish`
instead of globbing `bin/Release/*/publish`. Added an explicit publish-output assertion for
`JimsProxy.exe` + `HermesProxy.config` + `CSV/` so a rename breaks the build loudly instead of
silently producing an empty archive. The verify job asserts on **archive contents** (binary,
config, and a full CSV set) rather than executing the binary, which an Ubuntu runner
cannot do. Assets are renamed `JimsProxy-<tag>-win-x64.zip`. The release step now uploads into an
existing release instead of failing on create, since tags are frequently cut by hand.

An in-archive `README.txt` with setup notes was drafted for this change but split out
(2026-08-23): packaged prose belongs to the parked standalone-docs effort and ships only after
its own review. The archive is the three pieces the manual setup needs: `JimsProxy.exe`,
`HermesProxy.config`, `CSV/`.

**Verification:** YAML structure checked (5 jobs, single `windows-latest` build job, no tabs); no
stale binary references remain. The packaged layout matches the
`JimsProxy-v5.2.0-beta.4-win-x64.zip` asset built by hand and attached to the v5.2.0-beta.4
release on 2026-08-22, whose contents were field-tested against Kronos on 2026-08-20. **Field gate
pending:** the workflow itself has not been run since the fix — the first `workflow_dispatch` will
prove it end to end. Note that `workflow_dispatch` only becomes available once this file is on the
**default branch**, so attaching assets to an already-published tag requires it to reach `master`.

---

## 2026-08-22 — Retire the tracked `build-single/` distribution

**Issue:** `build-single/` was a prebuilt copy of the proxy committed into the repo — 100 files,
~115 MB, of which the exe alone was 80,146,765 bytes. It was stale (`5.0.6-latency-fixes.1`,
April 30), referenced nowhere in this repo or the launcher repo, and undownloadable: GitHub cannot
serve a directory, so using it meant cloning the whole repository. Every clone and every launcher
`git submodule update` paid for it.

**Change:** removed `build-single/` and added it to `.gitignore`, so a local publish into that path
is never re-committed. The prebuilt proxy ships as a release asset instead —
`JimsProxy-<tag>-win-x64.zip`, currently on v5.2.0 and v5.2.0-beta.4. Supersedes #458, which
proposed refreshing the directory rather than retiring it. Existing clones do not shrink: the blob
stays reachable in history, and rewriting the history of a public repo with forks is not worth it.
This stops the growth rather than reversing it.

**Verification:** `git grep build-single` returns no hits outside the directory itself, in this repo
or the launcher repo. Nothing unique is removed — all 98 CSVs under `build-single/CSV/` exist in
`HermesProxy/CSV/`, and the only other files were the stale exe and a stale `HermesProxy.config`
(pre-#490 `ClientBuild=40618`, `PacketsLog=true`). `git check-ignore -v` matches both
`build-single/JimsProxy.exe` and `build-single/CSV/*`.

---

## 2026-08-20 — Correct the shipped config defaults for standalone (non-launcher) use

**Issue:** `HermesProxy/HermesProxy.config` is what anyone building from source or running the
proxy without the launcher actually gets, and it had drifted from the client this fork targets.
`ClientBuild` shipped as `40618` (1.14.0) while development, testing, and the launcher's own
client check all pin 1.14.2 build `42597` (`repair.rs:145`, `EXPECTED_CLIENT_VERSION`) — and a
`ClientBuild` that does not match the running client fails login outright. `PacketsLog` shipped
as `true`, so every standalone session wrote a full packet capture to disk unprompted and
indefinitely; the launcher already forced this off, so only standalone users paid for it.
Separately, `ThreatEngine` and `ServerType` were the only two keys in the file with no
`Option/Description/Default` comment block, leaving a standalone user no way to learn what they
do — `ServerType` in particular silently selects the fork-specific item-data overlays loaded at
startup.

**Change:** `HermesProxy/HermesProxy.config` — `ClientBuild` `40618` → `42597`; `PacketsLog`
`true` → `false`; added full comment blocks for `ThreatEngine` and `ServerType`, documenting
`ServerType` values as `Kronos` (default) and `Generic`, with `Generic` stated as scaffolding for
future server support rather than a tested configuration. `ServerAddress` (`127.0.0.1`),
`ServerBuild` (`auto`) and `ClientSeed` deliberately unchanged — the first two are correct
generic defaults, and `ClientSeed` is the static-seed fallback users should never edit.
Data-only; no code change. The launcher writes its own config from a template (`setup.rs`) and
is unaffected.

**Verification:** XML parses clean, BOM preserved, file remains pure ASCII. **Field gate passed
2026-08-20** — a standalone run against Kronos using only the documented manual steps (take the
shipped config, edit `ServerAddress` and nothing else, start `JimsProxy.exe`, log in) reached
in-game with no errors, with no launcher involved at any step. That clears the change under
test: `ClientBuild=42597` is correct against the real 1.14.2 client and produces no version
mismatch. Test composition: 5.2.0-beta.4 exe (`f842db7d`) + `CSV/` + this config.

---

## 2026-08-20 — Unlock the shop's epic Reins of the Nightsaber (12303)

**Issue:** an undead player could not use the shop-bought **Reins of the Nightsaber (12303)**.
PR #280 unlocked 8627 — same display name, but NOT the item the shop sells — and missed 12303,
which stayed AllowableRace=1101 (Alliance-only) in both hotfix files. Wire analysis (30 beta.4
sessions) confirmed the proxy delivers this lock to every client at every login (the 42597 client
re-requests the full custom hotfix set per login), so the mount was blocked in every normal
session; the player's occasional "it worked" sessions are consistent with the hotfix failing to
apply that session and the client falling back to its more permissive native data. Audit against
the shop page's real item IDs confirmed 12303 is the ONLY sold mount still locked; the other 15
were correctly unlocked by #280 (whose delivery was verified clean on the wire, e.g. 8628 served
as -1 in 30/30 sessions).

**Change:** `CSV/Hotfix/ItemSparse1.csv` + `CSV/Hotfix/ItemSparse1.kronos.csv` — 12303
AllowableRace 1101 → -1. Data-only; no code change; no hotfix IDs shift.

**Verification:** full suite green; wire captures prove the bands this row rides are served every
login. Field gate: the reporting undead uses their Reins of the Nightsaber on a current build.

---

## Dispatch & Hook Points Map

This section documents where in the HermesProxy source the packet dispatch happens and where we've added instrumentation. Updated as we find each site.

*(to be populated during Phase 1 implementation — see plan at launcher-tauri for context)*

| Concern | File(s) | Entry point | Notes |
|---------|---------|-------------|-------|
| Program startup | `HermesProxy/Server.cs` | `Main` / static constructor | |
| Auth handshake | `HermesProxy/Auth/**` | *TBD* | |
| World server (faces client) | `HermesProxy/World/Server/**` | *TBD* | |
| World client (faces mangosd) | `HermesProxy/World/Client/**` | *TBD* | |
| Packet dispatch (modern → legacy) | *TBD* | *TBD* | |
| Packet dispatch (legacy → modern) | *TBD* | *TBD* | |

---

## Changes

## 2026-04-08 — Initial fork from HermesProxy master

**Issue:** HermesProxy upstream is archived; we need a maintained fork for the Classic 1.14 Launcher with better diagnostics for identifying translation bugs on Twinstar/Kronos servers.

**Change:**
- Mirrored from `WowLegacyCore/HermesProxy` via `git push --mirror` (full history preserved, including all tags v3.1 through v3.10)
- `HermesProxy/HermesProxy.csproj`: added `<AssemblyName>JimsProxy</AssemblyName>` so the output binary is `JimsProxy.exe` (was `HermesProxy.exe`)
- `HermesProxy/HermesProxy.csproj`: updated `Copyright` and `Authors` to credit both upstream and fork
- Added this `CHANGES.md` and updated `README.md`

**License:** Preserved GPL v3 LICENSE file unchanged. Our fork is also GPL v3. Source distribution obligation applies.

**Verification:** `dotnet publish -p:UsePublishBuildSettings=true -c Release -r win-x64 -o build/` produces `build/JimsProxy.exe` (to be confirmed once build script is written).

## 2026-04-18 — Xian55 rebase + Phase 1/Warden/KNOWN_BENIGN ports

Rebased onto [Xian55/HermesProxy](https://github.com/Xian55/HermesProxy) HEAD `2f62a4e` (v4.2.4) for 18 months of community fixes (Span-based packet rewrite, fixes for many of the issues catalogued in RESEARCH.md, working .NET 10 migration). All our previously-shipped JimsProxy changes ported on top:

- **Phase 1 structured JSONL logging** (originally `71c368a`): all 8 hook sites ported to match Xian55 file-scoped/nullable style. Critical: Phase 1's per-packet try/catch wrapper coexists with Xian55's `ProxyMetrics.RecordC{lient,Server}To{Server,Client}Latency` calls — both fire on every dispatch (one is opt-in via `--metrics`, the other always-on JSONL).
- **Warden handshake tolerance** (originally `bd8b2e3`): the C# fix landed; the bd8b2e3 net6 SDK pin was deliberately dropped because Xian55 is centrally net10. Whether Xian55's net10 build triggers Kronos Warden the way our naive net10 port did is the open empirical question for evening smoke test.
- **KNOWN_BENIGN allowlist** (originally `3eda291`): new file `HermesProxy/World/KnownBenignOpcodes.cs` (file-scoped namespace, matches Xian55 style). 31 opcodes marked as modern-only. Used by both WorldSocket (c2s) and WorldClient (s2c) to emit `packet.ignored` instead of `packet.untranslated` for known noise — keeps signal-to-noise ratio high in JSONL.

The `Log.StartStructuredLog()` eager-open (originally back-ported into bd8b2e3 as a side effect) was folded into the Phase 1 port commit since Settings.cs needs to call it during config load — before bd8b2e3's other changes.

Pre-rebase master HEAD: `95f5bf1`. New `rebase/xian55` branch tracks Xian55/master; this is the live branch going forward if the smoke test passes.

### Block 1 follow-ups (originally `57eb471`, ported manually post-rebase)

Three observation-layer improvements applied on top of the rebase commits above. Cherry-pick conflicted because 57eb471 was written against the pre-Xian55 structure (legacy namespace braces, HandlePacket without metrics coexistence); reapplied surgically:

1. **KNOWN_BENIGN v2:** +3 opcodes (`CMSG_MOVE_SET_COLLISION_HEIGHT_ACK`, `CMSG_GUILD_GET_RANKS`, `CMSG_GET_ACCOUNT_NOTIFICATIONS`) flagged as modern-only based on Block 1 Test 1.1 / 1.2 `packet.untranslated` noise. All Wrath+ / Cata+ / MoP+ subsystems with no 1.12 equivalent. Totals: 34 modern-only opcodes.
2. **Pre-dispatch `packet.in`:** previously hooked inside `HandlePacket`, which left 9 inline-handled opcodes (`CMSG_PING`, `CMSG_KEEP_ALIVE`, `CMSG_AUTH_SESSION`, `CMSG_LOG_DISCONNECT`, `CMSG_ENABLE_NAGLE`, `CMSG_CONNECT_TO_FAILED`, `CMSG_ENTER_ENCRYPTED_MODE_ACK`, `CMSG_AUTH_CONTINUED_SESSION`, `CMSG_SERVER_TIME_OFFSET_REQUEST`) invisible to JSONL. Hook moved upstream to `ReadData` switch entry; payload now carries `path: "inline" | "dispatch"` for pathway grouping. Unblocks AFK-kick investigation where we couldn't see CMSG_PING timing.
3. **Benign realmd close re-tag:** every successful login produced a red `Error | AuthClient | Socket Closed By Server` after auth completion because Kronos realmd intentionally closes the socket after serving the realmlist. `ReceiveCallback` now checks `_response.Task.IsCompleted` — if true, logs `Network` with "Realmd disconnected after successful auth (expected)"; if false, keeps the `Error` + `SetAuthResponse(FAIL_INTERNAL_ERROR)` path for real auth failures.

No behaviour changes to dispatch or translation; all three are observation-layer improvements.

## 2026-04-29 — Latency fixes: Nagle ignore + GCD double-cast window + RTT-adaptive offset

Three related latency improvements, shipped as PR #87 targeting beta.

### CMSG_ENABLE_NAGLE ignore

**Issue:** The 1.14 client sends `CMSG_ENABLE_NAGLE` when the user unchecks "Optimize Network for Speed," re-enabling Nagle's algorithm (~200ms write coalescing) on both the client-facing and server-facing sockets. For a game proxy that needs low-latency bidirectional forwarding, this adds pure delay.

**Change:** `World/Server/WorldSocket.cs` — the `CMSG_ENABLE_NAGLE` case no longer calls `SetNoDelay(false)`. The packet is still processed through decryption so the AES-GCM nonce counter stays in sync (per Xian55 fix `2960e77`). TCP_NODELAY, set at connection time in `WorldSocketManager` and `WorldClient.ConnectCallback`, is now permanent for the session.

**Verification:** JSONL confirms two `CMSG_ENABLE_NAGLE` events in test session when the setting is unchecked. No latency degradation observed post-fix.

### GCD double-cast window fix

**Issue:** `OnGcdTimerElapsed` (GlobalSessionData.cs) was clearing `_gcdExpireTimestampMs = 0` when the hold timer fired, removing GCD protection during the ~RTT window before the server responded with `SMSG_SPELL_GO`. Spam-presses during this window bypassed all guards (`IsGcdHoldActive()` and `HasStartedNormalCast()` both returned false) and sent duplicate casts to the server.

**Change:** Three sub-fixes in `GlobalSessionData.cs` and `World/Server/PacketHandlers/SpellHandler.cs`:

1. **Don't clear `_gcdExpireTimestampMs` on timer fire** — GCD stays active until natural expiry. Presses between `fireAt` and `expireAt` are caught by `IsGcdHoldActive()` and stored in the now-empty `_heldGcdCast` slot. The next `BeginGcd` (from incoming `SMSG_SPELL_GO`) picks them up.

2. **`HasForwardedPendingCast()` guard** (position 3 in HandleCastSpell) — catches presses after local GCD expires but before `SMSG_SPELL_GO` arrives. Uses `ForceHoldCast()` to store in `_heldGcdCast` and `SendCastRequestFailed` for displaced casts.

3. **Fire held cast on failure** — `TakeHeldCastIfReady()` in `HandleCastFailed` fires any held cast immediately when the server rejects the forwarded cast and GCD is no longer active, preventing the player from getting stuck.

Guard ordering in HandleCastSpell:
1. `HasStartedNormalCast()` → DROP (cast-time duplicates)
2. `IsGcdHoldActive()` → HOLD (instant-cast GCD window)
3. `HasForwardedPendingCast()` → HOLD (post-GCD forwarded cast window)
4. *(reserved for PR #86's `HasInFlightNormalCastForSpell()` → DROP)*
5. Normal forward path

**Verification:** Arcane Explosion spam on Kronos — each GCD window should produce exactly one `spell.held_fire` event. LoS-fail during spam should fire the held cast on failure.

### RTT-adaptive GCD fire offset

**Issue:** With `SpellCastEarlyFireOffsetMs = 0`, the held cast fires at exact local GCD expiry. Since `SMSG_SPELL_GO` must travel back from the server (~RTT/2) before the next GCD starts, each GCD cycle takes ~1700ms instead of 1500ms (verified: Arcane Explosion JSONL data shows consistent ~1700ms intervals, implying ~200ms RTT to Kronos).

**Change:** `GlobalSessionData.cs` + `World/Client/PacketHandlers/MiscHandler.cs` + `World/Client/WorldClient.cs` + `World/Client/PacketHandlers/SpellHandler.cs`:

- **RTT measurement:** Timestamps forwarded `CMSG_PING` sends in `WorldClient.SendPing` (covers both client-originated and proxy keepalive pings), measures `SMSG_PONG` returns in `MiscHandler.HandlePingResponse`. EMA-smoothed (alpha=0.2), requires 3 samples before activating (~45s warm-up at 30s ping interval with both client and keepalive pings contributing).
- **Adaptive offset:** `GetAdaptiveFireOffsetMs()` returns `Clamp(Round(smoothedRtt * 0.5), 0, 100)`. RTT/2 means the cast arrives at the server right as the server-side GCD expires. Capped at 100ms (covers up to 200ms RTT).
- **Static fallback:** During warm-up (`< 3` samples), falls back to the `SpellCastEarlyFireOffsetMs` config value (default 0, manual clamp 0–50ms). The adaptive path can reach 100ms because EMA smoothing provides its safety margin; the manual path stays conservative at 50ms max.
- **Diagnostics:** `rtt.sample` events log each measurement. `gcd.begin` events now emit `fire_offset_ms` (adaptive) and `smoothed_rtt_ms` for post-session analysis.

**Verification:** After 2+ minutes of play, `gcd.begin` events should show `fire_offset_ms > 0`. Arcane Explosion GCD intervals should decrease from ~1700ms to ~1600ms. Zero or near-zero `NOT_READY` failures expected.

## 2026-07-30 — Text emotes no longer cancel channels (#244)

**Issue:** /clap (any anim-bearing text emote) mid-bandage canceled the channel (#244). Vanilla's `HandleTextEmoteOpcode` (vmangos ChatHandler.cpp) interrupts channels + strips ANIM_CANCELS-flagged auras for every anim-bearing text emote; the 1.14 client happily sends the emote mid-channel and Kronos killed the bandage. Wire-proven on PTR 2026-07-30: channel death arrives one RTT (220ms) after `CMSG_SEND_TEXT_EMOTE`, vs natural 8.06s completion on the `/e` chat-emote control.

**Change:** `Server/ChatHandler.HandleSendTextEmote` drops text emotes while the local channel window is open; window tracked in `GameSessionData` from `MSG_CHANNEL_START/UPDATE` (duration-bounded + 2s grace, closed early on zero-time update). Event: `emote.text.dropped_channeling`. NOTE: the emote is silently dropped, not queued — whether true 1.14 wants queue-and-release is an open question on #244 (Blizzard Classic Era test requested); extracted as a single-concern slice from the #433 batch per the new one-by-one process.

**Verification:** PTR both phases wire-verified 2026-07-30 — unfixed: /clap and /dance each kill the channel in one RTT, `/e` control completes; fixed: both held (`dropped_channeling` events, ids 24/34), channel runs full 8s, post-channel /clap forwards normally with SMSG_EMOTE echo.

## 2026-07-30 — Player collision height matches the rendered model (#359)

**Issue:** Female tauren stuck in doorways they visibly cleared (Tarren Mill, #359) — fit at fresh login, permanently stuck after any shapeshift/unshift, mount/dismount, or cross-map teleport; relog cured it. Wire evidence (`.pkt` decode, 2026-07-29/30 PTR sessions): the proxy's synthesized `SMSG_MOVE_SET_COLLISION_HEIGHT` sent 3.29861 for ♀ tauren while the client rendered her at 2.47396-equivalent scale — the May 2026 tauren render fix (52ab6f88, CMS hotfix K=0.75) changed what the client renders but the collision math kept reading stock CMS, a 4/3 inflation. Fresh login only "worked" because a cache-ordering accident meant creates never emitted the packet at all (two competing height sources). The doorway was measured to sit in (3.012, 3.299): a visibly *taller* dire bear at a truthful 3.000 fit while the ♀ humanoid at an inflated 3.299 did not. Same inflation existed for ♂ tauren (3.012, sub-threshold on this door). The upstream `Math.Max` hitbox floor (_BLU 2023) also inflated CMS<1 forms (travel/NE cat/NE moonkin) above their visible size.

**Change:** collision ≡ visible model, one formula, every state (`HermesProxy/World/Client/PacketHandlers/UpdateHandler.cs`):
- `ComputeVisualCollisionHeight` (new, pure static): `CollisionHeight × ModelScale × CMS_effective × wire scale` — exactly the render pipeline established by 52ab6f88's DB2 parse. Drops the upstream Max() floor and the displayId-keyed `GetModelData` lookup.
- `GameData.GetClientEffectiveDisplayScale` + parsed `HotfixCreatureDisplayScales` (`GameData.cs`): the CMS the client actually renders with — hotfix override when pushed, else stock; auto-gated by which hotfix file the client build loads.
- Create-path cache publish reordered (`ReadValuesUpdateBlockOnCreate`): field cache now written before the store hook, matching values-path semantics, so login/teleport creates emit the same collision packet as every later update — one height source in all states. Side effect: the `unit.mount.changed`/`unit.dynamic_flags.changed`/`unit.npc_flags.changed` DebugOutput diagnostics stop firing their create-noise (0→X on create); note their genuine-transition logging was already dead (values path mutates the cache in place before the comparison) — pre-existing, not addressed here.
- New DebugOutput diagnostic `unit.collision_height.sent` (guid, display, mount, raw scale, height, reason).

Value deltas (vanilla): ♀ tauren humanoid 3.29861→2.47396, ♂ 3.01219→2.25914, travel 1.66667→1.33333, NE cat 1.875→1.6875, NE moonkin 2.125→1.9125, scale-buffed players now uniform; bear/dire bear/tauren cat/aquatic/ghost wolf/gnomes/all CMS=1 races byte-identical.

**Verification:** truth-table unit tests (`CollisionHeightTests`, 12 cases incl. field-observed corpus values) — red-run against the extracted upstream formula reproduced the wire values exactly (3.29861/1.66667/1.875) proving faithful extraction, green with the parity formula; full suite 771/771. Field: PTR ♀+♂ tauren at the Tarren Mill door — login/shift/unshift/mount/teleport must all produce identical packets (2.47396 ♀) and identical door behavior; forms and a non-tauren control unchanged on the wire.

## 2026-07-30 — Forward the "quest log is full" error (SMSG_QUEST_LOG_FULL)

**Issue:** Accepting a quest with a full log silently did nothing — vanilla answers with SMSG_QUEST_LOG_FULL (0x195, empty body) and the proxy dropped it (11 corpus sessions in DROPPED-S2C-AUDIT.md, #433; also personally observed — the error simply never appears through the proxy).

**Change:** Forward as modern `QuestLogFull` (0x2A87, empty body, TC-master-sourced) — `QuestPackets.cs` class + `QuestHandler.HandleQuestLogFull`. First s2c translation extracted from the #433 batch under the one-fix-one-PR process.

**Verification:** empty-body layout test; field gate (audit question U4): fill the quest log on PTR, accept one more — the red "Your quest log is full." error must appear. If the 1.14 client turns out to only render this via SMSG_DISPLAY_GAME_ERROR, this slice gets reworked before merge rather than shipping a silent no-op.

## 2026-07-30 — Chronoboon tooltip refreshes at every login from the server's own template push (#446, Mirasu)

**Issue:** The boon's server-rewritten tooltip (the stored world-buff list) went stale on the 1.14 client whenever the state changed where the proxy couldn't see it (e.g. store/restore in a native 1.12 session, then a proxied login) — the client caches item templates per id and never re-queries, worst case a supercharged boon rendering the default empty tooltip until the next proxied use.

**Change:** Kronos-gated, keyed on the boon entry (`GameData.KronosChronoboonEntry` 25007). Kronos PUSHES the per-player rebuilt boon template unsolicited during login (a solicited entry query answers with the BASE template — 2026-07-30 log — so the push is the only correct login-time source); `HandleItemQueryResponse` remembers it, and `StoreObjectUpdateInternal` mints a fresh alias from it before the entry substitution on the boon's create — the natural create carries the never-seen alias id, no destroy+recreate in the normal path. Unchanged relogs skip the re-mint (Name/Description compare). Ordering fallback parks the GUID until the push lands (then mint + destroy/recreate, the validated use-path flow). Cooldown correctness: `SMSG_SEND_KNOWN_SPELLS` item cooldowns now also captured keyed by item entry (store and restore are different spells), and the true remaining sweep is repainted after the aliased create forwards. Events: `item.chronoboon.login_refresh_at_create` / `_waiting_push` / `_after_push` / `login_cooldown_repaint`.

**Verification:** Kronos PTR 2026-07-30 — native-1.12-stored buffs show correctly at 1.14 login first try; a pre-fix stale alias was detected and self-healed; restore and re-store through the proxy each re-minted from the post-use push; bag clink intact; no parse failures in session JSONL.

## 2026-07-30 — Pair Kronos's empty-GUID inventory rejection with the pending item cast (#442)

**Issue:** An item double-press straddling its own SPELL_GO (window = client frame time, so low raid FPS widens it) passes the then-empty dup guard; Kronos rejects the second CMSG_USE_ITEM with SMSG_INVENTORY_CHANGE_FAILURE carrying result 23 and BOTH item GUIDs EMPTY (sealed live 2026-07-29, raw wire `17|0000|0000|00`). The GUID-keyed dequeue matches nothing and the orphaned queue entry is unreapable (unstarted, IsOffGcd since #345, never SPELL_FAILURE-peeked) — `HasForwardedPendingCast()` jams every on-GCD press silently until relog or cross-map transfer, and that item stays dead for the session.

**Change:** `GlobalSessionData.TryDequeueOldestUnstartedItemCast` — an anonymous (empty-GUID) rejection pairs FIFO with the oldest forwarded-unstarted item-use entry and releases its button with DontReport (`ItemHandler.cs`, both wire variants). Deterministic packet pairing, no timers. Review hardening: empty GUIDs never enter the GUID-keyed dequeue (`TryDequeueItemCast` early-return — a `default` GUID would value-match normal spell entries and evict a healthy cast), and the vanilla handler gates the fallback on the pre-backfill WIRE GUID so the keyring move-backfill can't mask it. Known accepted edge: two different items in flight plus an unrelated empty-GUID inventory failure inside one RTT can wrong-evict — cosmetic, self-limiting. Ungated events: `cast.item_use_rejected_by_inventory` (result, dequeued_via guid|fifo_fallback), `cast.result.discarded` (the previously-invisible status≠2 CAST_FAILED swallow).

**Verification:** 9 state-layer tests (`ItemUseInventoryRejectionTests`, review pins proved red against unguarded code first); suite green. Field gate before tag: spam a gem across its own GO at `/console maxfps 10` — expect `dequeued_via: fifo_fallback`, no `spell.held_pending`, casting uninterrupted, item usable after cooldown.

## 2026-08-02 — World-entry window tripwire (stage 0, DebugOutput-gated)

**Issue:** The world-transition loading screen is an unguarded forwarding window: from SMSG_TRANSFER_PENDING until CMSG_WORLD_PORT_RESPONSE the proxy forwards everything the legacy server sends straight through, while the modern client silently discards state addressed to movers it hasn't created yet (documented precedent: the stuck-logout-stun create-baked root, #431). Suspected to explain a family of stuck-state bugs — post-BG-exit movement lockup (primary, `/reload`-curable), stuck action buttons, taxi/mount desync — whose intermittence would track loading-screen duration (machine-dependent). Nothing was measured yet: no record of what actually lands in the window or how long the window lasts. See WORLD-ENTRY-CONTRACT-INVESTIGATION.md.

**Change:** Diagnostics only, zero behavior change, all emission gated on `DebugOutput`. `GameSessionData` gains four window-telemetry anchors (seq, transfer-pending tick, NEW_WORLD tick, forward count). Events: `worldentry.window.opened` / `.new_world` / `.aborted` (Client/MovementHandler.cs), `worldentry.window.closed` with the NEW_WORLD→ack `duration_ms` (Server/MovementHandler.cs), and the core tripwire `worldentry.window.forward` in `WorldSocket.SendPacket` — the sole choke point to the modern client — logging seq/phase/conn/opcode/size/ms plus best-effort `MoverGUID` (cached per-type reflection, window-only) and `mover_is_self`. Per-window cap of 1000 forward lines; `.closed` reports `forward_lines_suppressed` so truncation is never silent. `worldentry.client_signal` records the candidate readiness signals (`loading_screen_notify`, `set_active_mover`, `init_active_mover_complete`) with window-relative timing to pick the right replay trigger for a future hold-and-replay contract.

**Verification:** Build clean, suite 781/781. Field use: a few BG exits / hearths / portals on a DebugOutput build — window empty of state-bearing packets kills the hypothesis; force ops / teleports / player-addressed state in the window names the hold-list for the stage-2 contract.

## 2026-07-31 — Hold the ghost-swing preempt stop until after the killing-blow ASU (#450)

**Issue:** A melee killing blow could present as a fresh swing on the corpse — floating damage text plus swing sound seconds late, after the loot window was already open (#450). Wire-proven (`modern_42597_1785515213.pkt` + `jimsproxy-20260731-092645.jsonl`): Kronos emits the killing blow's SMSG_ATTACKER_STATE_UPDATE **after** SMSG_PARTY_KILL_LOG in the same-ms burst — its norm for every melee kill (death handling runs nested inside swing processing, so announcements unwind inside-out) — and #389's preemptive SMSG_ATTACK_STOP (NowDead), emitted inline from the kill-log handler, landed between the kill and the hit; the modern client, told its attack had already stopped, re-played the late hit as a new swing. Secondary finding fixed here too: the trailing blow's damage re-created the dead mob's ThreatTracker list (THREAT_UPDATE/HIGHEST_THREAT_UPDATE for a corpse until the death values-update cleared it ~20ms later).

**Change:** The preempt stop is now **armed** by `HandlePartyKillLog` (same `TryClearSettledAttackTargetOnDeath` gate — the #321 swing-state contract is untouched) and flushed hit-first by whichever trigger fires first (`Client/CombatHandler.cs`, `WorldClient.cs`, state on `GameSessionData`): the local player's ASU on the armed victim forwards → the stop rides right behind it (`flush:"asu"`); the receive loop finds the legacy socket drained when no hit trails, e.g. spell killing blows (`flush:"drain"` — same read pass, not a timer; a mid-burst TCP segment boundary can only reproduce the old inline ordering); a second kill re-arms (`flush:"rearm"`, older stop flushed immediately); the server's own player ATTACK_STOP echo consumes the armed stop silently (no duplicate). `combat.attack_stop_preempted` keeps its name and gains the `flush` field. ThreatTracker (`ThreatTracker.cs`): `OnMobKilled` (kill-log path only) tombstones the guid and clears; `AddThreat`/`SetThreat`/`SetToTop` no-op while tombstoned (DebugOutput-gated `threat.dead_mob_add_ignored`); any lifecycle signal — combat-state observation on either edge, destroy, leave-combat wipe, reset — disarms, so a respawned mob reusing the guid is never blocked; evade/leash `ClearMob` deliberately does not tombstone.

**Verification:** 14 state tests (`AttackStopPreemptOrderingTests` + `ThreatDeadMobTombstoneTests`), tombstone red-proven. Suite 847/847 after the beta merge-in. **In-game 2026-08-12** (session `20260812-141139`, 9 melee kills): `flush:"asu"` 9/9, kill→blow gap 0–6ms, tombstone 9/9 with zero corpse-threat resurrections; same-hour stock control (`20260812-142924`, same mobs, 5.2.0-beta.2) showed the inverted presentation the fix removes (mob visibly dying before the final hit renders). Residual on both builds, out of scope here: the "damage text a beat after death" inherent to Kronos's announcement order, and `ATTACKSWING_DEADTARGET` errors 0.2–1.6s after every kill (Kronos keeps the server-side swing running because the post-#389 client no longer sends CMSG_ATTACK_STOP after kills — planned follow-up PR). Issue #450 stays open for field observation at the beta this ships in.

## 2026-08-02 — Resurrection sickness keeps its debuff timer (same-tick aura slot swap race)

**Issue:** Res sickness at a spirit healer showed no countdown on the debuff for the whole session. Wire-proven in `jimsproxy-20260802-182258.jsonl`: vanilla cores send SMSG_UPDATE_AURA_DURATION immediately at aura apply but batch the field update to end of tick, so on a spirit-healer res the sickness timer arrives ~8 ms BEFORE the UPDATE_OBJECT that swaps the player's slot 32 directly from Ghost (8326) to Res Sickness (15007) — no empty pass, deterministic every res. The UpdateHandler swap-wipe guard (added for the Rupture Y→X stale-duration bleed in #435's squash `8cdcb544`, 2026-07-27 — making this a v5.2.0-beta.1 regression; 5.1.9 stable unaffected) saw prev-emitted Ghost ≠ 15007 and cleared the freshly stored server-authoritative duration; every fallback then missed (sentinel `-1`, no AuraDurations CSV row for 15007, expiry restore is create-only) and the aura went out without the Duration flag (`aura.slot.set` `duration_full:0, duration_left:-1`, still 0/-1 on the re-emit 16 s later).

**Change:** `GameSessionData` gains `UnitAuraDurationPushTime` — per (unit, slot) TickCount written ONLY by the two server duration-push handlers (`HandleUpdateAuraDuration`, `HandleSetExtraAuraInfo` in Client/SpellHandler.cs), never by emit-path stores (finisher snapshot, expiry restore), plus `HasFreshAuraDurationPush` (1 s window, wraparound-safe). The swap guard in Client/UpdateHandler.cs keeps the stored duration when a push for that exact slot is fresh (emits ungated `aura.duration.preserved_on_swap`), and still wipes otherwise — stale-Y durations are always older than the window at swap time, so the Rupture fix is preserved (pinned by test red-proof against the tempting wrong implementation that reads the shared emit-path timestamp dict). `ClearAuraDuration`/`EvictUnitAuraState` drop the push entry with the rest. Known accepted edge: a self-aura duration refresh followed within 1 s by a direct same-slot replacement would briefly show the old spell's duration on the new one — requires refresh+replace across adjacent server ticks, self-corrects on the next update. Noted, unfixed here: `HandleUpdateAuraDuration` still attaches a racing push to the *cached* (stale) slot occupant and records its expiry under that old spell — cosmetic 8 ms blip, overwritten by the swap emit.

**Verification:** 9 state-layer tests (`AuraDurationSwapPreserveTests`) incl. the logged 8 ms sequence end-to-end at state level and the emit-path-stores-don't-arm pin; red-proof pass confirmed each implementation line is load-bearing (wrong-dict, missing clears → 4 red). Suite 790/790. Field gate: die, res at a spirit healer, expect `aura.duration.preserved_on_swap` (prev 8326 → 15007) and a ticking countdown on the debuff.

## 2026-08-03 — Carried-root cure + root-ceremony breadcrumb (the BG-exit movement lockup)

**Issue:** After leaving a battleground — reported specifically by players who spam-click "Leave Battleground" the instant it appears — the player arrives able to turn, mount and cast but unable to move or jump, permanently, cured only by `/reload` or relog (#328 family). Root cause chain, established over rounds of RE + live harness runs: every Kronos arrival force-roots the player (ROOT ×2, unroot ~1s later — wire-verified 18/18 arrivals); an instant leave departs while the BG-end root is being removed, the server's unroot fires in the between-maps window and is silently discarded (cmangos `Unit.cpp:751` `!IsInWorld()` — deterministic), and the client arrives still force-rooted while the server considers it mobile. Harness-proven equivalence: swallowing exactly one unroot reproduces the reported symptom table including the `/reload` cure.

**Change:** `World/Client/WorldEntryCeremony.cs` (pure logic + tests, TransportClearGate precedent). **(a) The cure:** `GameSessionData.ClientBelievesRooted` tracks what the client was last told about its root state (set on self force/spline root forwarded, cleared on either-family unroot — live-verified the client honors both); on crossing a loading boundary still rooted, the proxy synthesizes the missing force-unroot: cross-map at the player's first destination update after NEW_WORLD (delivered end-of-UPDATE_OBJECT, the stuck-stun pattern, so it can never race the create), same-map (hearth/tele/portal) at the client's teleport-ack. Sentinel counter `0xFFFFFF02`; the client's ack is swallowed (`worldentry.carried_root.cure_acked`) so the legacy server never sees an ack for an op it didn't send. Gate is belief-ONLY — deliberately not gated on destination movement flags, which are an echo of the client's own reported (stuck) state and provably veto the cure forever; a legitimately rooted cross-map arrival is re-rooted by the server's own arrival ceremony. Config kill switch `WorldEntryCarriedRootCure` (default true; cure synth only — the breadcrumb stays active regardless). **(b) Always-on breadcrumb:** per-arrival ceremony accounting (root/unroot forwards + acks + spline-family legs + mover-init) flushed at the next boundary (next login-verify / transfer / legacy disconnect); an unclosed ceremony logs ONE `worldentry.ceremony.unclosed` line so any field Export Diagnostics carries the discriminator (never-sent vs client-swallowed vs wrong-family) with DebugOutput off.

**Verification:** Suite 791/791 (10 new: unclosed/anomalous truth tables anchored to the healthy 18/18 shape and the stuck-stun golden capture's missing-ack fingerprint, belief-only gate, sentinel disjointness). Live end-to-end on PTR (2026-08-03): manufactured strand at login (harness swallowed one unroot; player fully movement-locked, `/reload`-curable — the red case), then with the cure: hearth and mage teleport each arrived mobile with no `/reload`, wire showing `carried_root.armed` → `carried_root_cured` → the client ACKING the synth unroot. Field gate: BG spam-click reports should cease; any residual lockup now arrives with the breadcrumb naming its failure mode.

## 2026-08-08 — Merge login-time server evictions into one clean load (instance-reset trick stuck-loading)

**Issue:** Logging in while instance-reset-capped after the Maraudon reset trick (hand lead to an alt, /camp inside, alt kicks the offline main) sticks the first login on the loading screen forever (force-close required). Wire-proven (DebugOutput captures 132646 L4, 181335 L2; "Bad Logins 4" corpus 7/7): the login lands at the stale inside-instance position (`SMSG_LOGIN_VERIFY_WORLD`, e.g. map 36/349) and 8–19ms later the server evicts to the continent (`SMSG_TRANSFER_PENDING` + `SMSG_NEW_WORLD` → map 0/1) because the capped character can't get a new instance copy. The 1.14 client fully processes the transfer (WORLD_PORT_RESPONSE +431ms, INIT_ACTIVE_MOVER_COMPLETE +688ms, server streams live) but the aborted login-load's loading screen never dismisses (nested loading-screen enable never unwound — Mirasu R48 §2(b)). The healthy post-force-close relogin — a single clean login straight to the continent — proves the merged shape works.

**Change:** Hold-and-merge for instanced-map logins (`World/Client/LoginEvictionHold.cs`, state on `GameSessionData`, wiring in Client `CharacterHandler`/`MovementHandler`/`UpdateHandler`/`WorldClient`). When LOGIN_VERIFY_WORLD names MapID > 1, the client-facing world stream is held in arrival order (proxy-side processing unchanged; realm traffic passes). Release is strictly packet-driven — no timers:
- TRANSFER_PENDING arrives → swallowed client-side; the NEW_WORLD that follows is **merged**: the held login-verify is rewritten to the transfer's destination (map/pos/facing from the payload — different dungeons evict to map 0 or 1; never hardcoded), the held `WorldServerInfo` difficulty fields are rewritten to match, the queue flushes, TRANSFER_PENDING/SuspendToken/NEW_WORLD/ResumeToken are never sent, and the proxy synthesizes the `MSG_MOVE_WORLDPORT_ACK` the client will never produce. `IsFirstEnterWorld` stays true (the SMSG_INITIALIZE_FACTIONS TimeSyncRequest synth and LOGIN_SET_TIME_SPEED must still run) and the deferred transport synth stays in Login mode.
- First SMSG_UPDATE_OBJECT arrives instead → healthy login, queue flushes unmodified (cost = the create-arrival delay, ~4–200ms observed, instanced logins only).
- TRANSFER_ABORTED while holding → swallowed (client never saw the transfer), hold drops back to plain holding.
- Legacy disconnect → fail-open flush in `WorldClient.Disconnect` (direct instance-socket sends; teardown threads must not enter the wait-for-socket loop).
Config kill switch `LoginEvictionMerge` (default true). Events: `login.eviction_merge.merged` / `login.eviction_hold.transfer_pending` / `.transfer_aborted` / `.flushed_fail_open` always-on (fire only on the bug/anomaly); `.started` / `.released_healthy` DebugOutput-gated (fire per instanced login). Deliberate divergence from the client-acked path: `PendingPostTeleportRunSpeedReassert` is not armed (the client does a full login load; speeds come from the create). The downstream stunned/no-turn state on the SECOND login (construction-deep client latch) is a separate fix, pending client-RE confirmation — this change cures the first-login hang, which is also the gateway to that state.

**Verification:** 20 state-machine tests (`LoginEvictionHoldTests`): arming gate (instanced/continent/reconnect/kill-switch), arrival-order release, transfer-wins-over-update rule, merge rewrite both directions (continent + instanced destinations), bare-NEW_WORLD defensive merge, abort recovery, fail-open from both armed phases, stray-registration edge. Red-proven: neutering the merge rewrite fails exactly the 3 rewrite tests. Full suite 801/801. Field gate before tag: capped Deadmines/Mara reset repro (James's 2-account variant) with DebugOutput+PacketsLog — expect `login.eviction_merge.merged` on the previously-stuck login, loading screen dismisses, `loading_screen_notify(showing=false)` present, and the follow-up login needing no force-close. **Field-verified 2026-08-09** (session 20260809-002143: merged event, dismissal +568ms, landed outside, no force-close; healthy control unchanged).

## 2026-08-09 — The wedge-login "stunned" lock and invisible world: stale CurrentMapId poisons every UPDATE_OBJECT's map header (instance-reset stun, step 2 — THE root cause)

**Issue:** The second half of the capped instance-reset bad login: the player lands outside but **cannot turn or cast** ("You can't do that while you are stunned") while walk/strafe work; `/reload` doesn't fix it, relog does. The same logins also historically showed the **invisible-mobs / partial-world** symptom (reporter's original complaint). Root cause — a pre-existing upstream line of our own, exposed by any login whose landing map differs from the map the client *opened its loading screen with*: `Server/PacketHandlers/CharacterHandler.HandleLoadScreen` trusted the client's `CMSG_LOADING_SCREEN_NOTIFY` MapID unconditionally and wrote it into `GameState.CurrentMapId`. The notify **echoes the char-list map** (e.g. 36, where the player camped inside the instance), not where the server actually put them (map 0 after the eviction/merge). And `UpdateObject.Write()` (`UpdatePackets.cs`) stamps `CurrentMapId` into the **MapID header of every `SMSG_UPDATE_OBJECT`** — which the 1.14 client validates against its own map, **silently discarding mismatched packets**. So from the loading screen's dismissal onward the client received no object update at all: the server's stun-clear (+1.2s) never applied (turn/cast stay locked — the client rationally still believes it is stunned), and no new creates applied (invisible world). Walk/strafe kept working because unroots ride `SMSG_MOVE_UNROOT` force-ops, which carry no map header. `/reload` can't fix proxy-side corruption; relog sends a fresh, correct notify. Diagnosed via a build-interleaved field experiment (5/5 clean with the fix vs 0/4 without, same evening, same repro) after the client-side "construction latch" and "op ordering" hypotheses were falsified in vivo; the smoking-gun capture shows `showing=false, map_id=36` arriving while the client stands on map 0, with `CurrentMapId` corrupted from that instant.

**Change:** `Server/PacketHandlers/CharacterHandler.HandleLoadScreen` — only accept the client's notify map when the proxy has nothing better (`CurrentMapId == null`); server-derived sources (`LOGIN_VERIFY_WORLD` / `NEW_WORLD` / `INIT_WORLD_STATES`) are authoritative and always follow. One-line guard; the client's word is now only used to seed an otherwise-unknown map at session start.

**Verification:** field-proven the night of 2026-08-09 across an interleaved build matrix (all runs the same capped-reset wedge, two characters): builds without the guard locked every time (18:43, 22:11, 23:14); builds with it were clean five out of five (21:05, 21:13, 21:14, 22:15 ×2) — including back-to-back slot-switch comparisons minutes apart. Mechanism confirmed three ways: the map-header write site in `UpdateObject.Write()`, the captured stale-notify write in the locked runs, and probe packets built from the corrupted value targeting map 36 while the player stood on map 0. Field gate before tag: capped wedges show turn+cast immediately with full mob visibility; healthy logins unchanged.

## 2026-08-09 — Hold pre-create self control ops until the first self create block (login hardening)

**Issue:** On the wedge login the self-create is server-stalled ~600–800ms, so the arrival control ops (`SMSG_MOVE_ROOT` + `SMSG_CONTROL_UPDATE`, then root/ctrl/unroot) reach the client **before the player object exists** — the only entry shape in the corpus with ops-before-create (healthy logins and transfers deliver creates first, 12/12). Those early ops went permanently unacked by the client (documented R49 §4 dead-zone behavior). Originally built as the suspected stun-lock cure; the field falsified that (the lock was the map-header bug above), but the hold measurably fixes the protocol pathology: with it, the client acks **every** force-op leg (previously 2 roots → 1 ack; now 4/4 legs acked at ~+377ms).

**Change:** `World/Client/PreCreateOpHold.cs` (state machine, state on `GameSessionData`). From login-verify until the first self create block forwards, self-addressed `MOVE_ROOT`/`MOVE_UNROOT`/`CONTROL_UPDATE` (+ its paired walk-fix speed reassert) / server `MOVE_TELEPORT` are held in arrival order (capture sites = their Client/MovementHandler translation handlers; our own transport-clear synth is deliberately not held). Release is packet-driven, no timers: the self create's `UPDATE_OBJECT` and aura updates forward → held ops flush in order behind them (marked in `DetectStuckLogoutStunAtSelfCreate`, flushed at `HandleUpdateObject`'s tail); login failed → discard; legacy disconnect → fail-open flush. General per-login rule (zero-cost on healthy logins — nothing is ever held); never arms on seamless-reconnect verifies. Kill switch `LoginPreCreateOpHold` (default true). Events: `login.precreate_op_hold.released` (always-on, fires only when ops were actually held), `.flushed_fail_open` / `.discarded_login_failed`.

**Verification:** 13 state-machine tests (`PreCreateOpHoldTests`), red-proven (neutering the create-gating fails exactly the release-requires-create test). Full suite 814/814. Field: wedge logins show the release event with all legs subsequently acked; healthy logins show no event and are unchanged. Shipped as part of the tested-together configuration that went 5/5 in the field.

## 2026-08-11 — Stop printing every outbound chat body to the debug console

**Issue:** `SendMessageChatVanilla` logged the whole outbound message body on every chat the player sent: `Log.Print(LogType.Debug, "RAW CHAT INTERCEPTED: " + msg)`. Two costs. **Privacy** — every caller routes through it, whisper bodies included (`Server/PacketHandlers/ChatHandler.cs:146`), so any session with `DebugOutput=true` streamed the player's private messages to the console; that is the developer's permanent setting and the one we ask reporters to turn on. **Corrupted output** — addon-language bodies are DEFLATE binary, decoded 1:1 as Latin1 since `c63d6150` (#361) so all 256 byte values survive; embedded `0x0A` split the line into fragments that carried no `HH:MM:SS | Debug |` prefix, and the C0 controls rendered in the launcher's Debug Console as unlabelled memory-dump gibberish. The line was never instrumentation anyone wanted: `f667118` ("Fix item linking in chat", 2026-04-20) added it as a bare `Console.WriteLine` while developing the item-link regex directly beneath it, and `451a9c68` demoted it to Debug a week later because it was drowning out warnings in diagnostic bundles. `Log.Print` output never reaches the JSONL, so it could not be used for post-hoc diagnosis either — and the WotLK twin `SendMessageChatWotLK` has never had the line.

**Change:** Removed the `Log.Print` (`World/Client/PacketHandlers/ChatHandler.cs`), leaving a comment at the site so it isn't reintroduced. No replacement trace: the outbound-chat concerns we actually debug each already emit a targeted `Log.Event` at their own translation point (`chat.item_link.translated` for the very fix this line was scaffolding for, plus the HealComm, PallyPower interop, KTM threat and JP sideband events), and a generic per-message event would flood the JSONL with addon heartbeats — the exact noise `451a9c68` was fighting. The Latin1 decode is load-bearing for addon comms and is untouched. A sweep of every `Log.Print` / `Log.PrintNet` in `HermesProxy/` and `Framework/` confirms this was the only message body reaching the console; the rest log identity or metadata (account name at auth, `char@realm` on AccountData errors, realm names, CSV-vs-server item-name mismatches) and are unchanged. Left deliberately alone for now: three ungated `Log.Event` calls that put **addon** payload bodies in the JSONL — `addon.whisper_inform.dropped` (`Client/PacketHandlers/ChatHandler.cs:314`) and `AddonInteropTranslator.cs:278`/`:336` — which are named diagnostics attached to the live PallyPower work, though they are per-message and the JSONL is what Export Diagnostics ships.

**Verification:** Build clean, suite 781/781. Console output is the entire behavioural surface, so there is nothing else to drive. The launcher already handles the cosmetic half independently (continuation fragments inherit their parent message's suppression verdict, and lines containing C0/DEL characters are dropped), so multi-line proxy output that matters — stack traces — still displays in full.

## 2026-08-12 — Next-melee / auto-repeat slot wedge on suppressed transient failure (Raptor Strike stops working)

**Issue:** With `SuppressSpellCastErrors` on, a transient CAST_FAILED (NotReady/SpellInProgress) for a next-melee or auto-repeat spell was swallowed by the suppression early-return in `HandleCastFailed` without clearing `CurrentClientNextMeleeCast`/`CurrentClientAutoRepeatCast` — those slots live outside `PendingNormalCasts`, so the dequeue there misses them. The occupied slot then makes `HandleCastSpell` locally reject every later press (silent, never forwarded) until relog. Trigger is routine: the 1.14 client's spell-queue window sends the press ~0.3s before the vanilla cooldown ends, Kronos bounces NotReady, wedge. Evidence: jimsproxy-20260812-180528.jsonl — `cast.error_suppressed reason_id=60` at t=741.8s, then ~100 Raptor Strike presses with `cast.received` and nothing else through log end; identical single-suppression→107-dead-presses signature in jimsproxy-20260811-185746.jsonl (that day's NOTINRANGE/BADFACING spam was the auto-attack swing, not the strike — presses never left the proxy).

**Change:** `World/Client/PacketHandlers/SpellHandler.cs` (`HandleCastFailed`): the suppression early-return now excludes failures matching either special slot (mirrors the exclusion the transient-stale-drop branch above it already had) so they fall through to the special-cast branch, which resolves and clears the slot exactly as it always did with suppression off; that branch sends `DontReport` instead of the converted reason when suppressing, so the red error text stays hidden while the button state clears. New event `cast.special_slot_failure_resolved` (spell_id, reason_id, slot, suppressed, retry_scheduled) — DebugOutput-gated (gated at merge per the diagnostics policy: it fires on every special-slot failure including each Auto Shot out-of-range bounce). Blast radius: only spells that can occupy the slots — on-next-swing attacks (Heroic Strike, Raptor Strike, Cleave, Maul + NPC variants in MeleeSpells1.csv) and auto-repeat (Auto Shot, wand Shoot) — and only under suppression+transient; suppression off is bit-for-bit unchanged.

**Verification:** Build clean, suite 847/847 on this branch. Field-tested 2026-08-12 on the stacked build (Raptor Strike no longer wedges through repeated cooldown-window presses). Field gate: spam Raptor Strike through its 6s cooldown on a target that stays alive — pre-fix this wedges within a few fights; post-fix expect `cast.special_slot_failure_resolved slot=next_melee suppressed=true` at each early-press bounce (DebugOutput on) and the next press after cooldown fires normally.

## 2026-08-13 — Clear the auto-attack handshake on an empty-victim ATTACK_STOP

**Issue:** Charging a mob that was evading/leashing back from another fight locked the player out of fighting it — zero melee swings for the rest of the session, and (via rage starvation) abilities refused client-side, reading as a broad combat lockout; movement unaffected (reported 2026-08-12, warrior vs a wolf returning from killing a critter). Wire-proven (`modern_42597_1786595484.pkt`): Kronos answers the Charge with `SMSG_ATTACKSTOP(player, EMPTY)` instead of `ATTACK_START` when it refuses the engage; `HandleAttackStop` treated any non-matching victim as a target-switch and preserved the handshake, so `CurrentAttackTarget` stayed pinned and the swing de-dupe guard ate every later `CMSG_ATTACK_SWING` at that mob. 2-of-8 Charges in the capture hit it (both against mobs fresh from another fight); the empty-victim sibling of `8c2c34e6`, which fixed the named-victim form untested.

**Change:** `GameSessionData` gains two pure operations — `TryBeginLocalPlayerAttackSwing` (the de-dupe guard + handshake set, from Server/CombatHandler) and `ApplyLocalPlayerAttackStop` (the four-branch stop bookkeeping, from Client/CombatHandler, returning a `PlayerAttackStopOutcome` so the socket layer only owns forwarding a deferred stop). One behavioral clause added: an **empty** stop victim counts as a rejection (it cannot be a stale stop for the old target of a switch — it means "you have no attack target at all") and clears `CurrentAttackTarget` + `WaitingForAttackStart`. Over-clearing is the safe direction: worst case is one redundant `CMSG_ATTACK_SWING` forwarded — what the client asked for; recovery is inherent since a cleared target always passes the de-dupe guard.

**Verification:** 7 tests (`AttackStopEmptyVictimWedgeTests`) pinning all four stop branches + both swing branches — the truth table `8c2c34e6` never had; the wedge test replays the captured packet sequence verbatim. Red-green-red: reverting only the empty-victim clause fails exactly that test with exactly the fall-through outcome. Suite 854/854. In-game gate on the re-cut beta.3 build: charge a mob returning from another fight — auto-attack must engage (or recover) normally; before the fix, 2-for-2 wedges.

## 2026-08-13 — Chronoboon chat links: silently dropped by Kronos V / dead for receivers

**Issue:** Shift-clicking a Chronoboon Displacer into chat produced a message nobody ever saw, or a dead link. Three stacked failures. (1) After first use the boon is presented to the 1.14 client under a throwaway alias entry (the dynamic-tooltip mechanism from #385), so the outbound link carried an entry the legacy server has never heard of. (2) With the id fixed, live Kronos V still silently dropped the whole message while PTR accepted a byte-identical link — live validates the link's `[name]` against item 25007's static proto name ("Chronoboon Displacer") and our link carried the dynamic charged name ("Supercharged Chronoboon Displacer XL"). (3) With the name fixed, the echoed 25007 link rendered dead on our own client, which never re-queries 25007 (it renders from incomplete login-pushed data). Logs: jimsproxy-20260810-135900.jsonl (`chat.item_link.translated item_id=135138` outbound), PTR-vs-live captures 150112 (identical outbound, PTR round-trips, live drops), 151035 (base name accepted live).

**Change:** `World/Client/PacketHandlers/ChatHandler.cs`, three-part translation. c2s: any alias-band item id in an outbound link is rewritten to the real entry 25007 (`GameData.IsItemEntryAlias` range check, so an alias evicted by a mid-session re-mint still resolves), and any boon link's `[name]` is forced to the static base name (new `GameData.KronosChronoboonBaseName`) so it passes the server's validation. s2c: our OWN echoed 25007 link (gated on sender == current player) is rewritten to `GameData.CurrentChronoboonAlias` — the newest alias the client has already fully resolved, set at mint in `QueryHandler.cs` — with the state-correct filled/empty display name taken from the alias template. Incoming boon links from other players are deliberately untouched: they encode the sender's stored buffs in the link fields and resolve to the sender's boon (rewriting them to our alias showed the wrong boon — regression caught in log 152722 and fixed with the self-message gate). `CurrentChronoboonAlias` is reset at each character login (`Server/PacketHandlers/CharacterHandler.cs`) so a boon-less character never inherits another character's alias. Diagnostics (`chat.item_link.alias_resolved` / `.chronoboon_to_alias` / `.chronoboon_outbound`) are DebugOutput-gated, and the outbound event records the rewritten LINK substring only, never the message body — both applied at merge per the diagnostics + #463 privacy policies.

**Verification:** Confirmed live on Kronos V 2026-08-10 (log 151035): boon link accepted and rebroadcast, echo rewritten 25007→alias, rendered with the charged name and full buff tooltip. Cross-character stale-alias regression re-tested after the self-message gate. Build clean, suite 847/847 on this branch. Known limitation (accepted): our 1.14 client's outbound link reads as an empty boon to OTHER players — the buff-encoding fields are stripped by the alias round-trip; native 1.12 senders are unaffected.

## 2026-08-14 — Restore the speculatively-removed predecessor rank on confirmed learn (Shadowguard lower ranks "not learned")

**Issue:** After training a new rank of a downrankable spell at a trainer, every lower rank of that spell was locally rejected with "ability is not learned" for the rest of the session (relog cures) — reported on the troll priest racial Shadowguard, which works normally on a native 1.12 client. Cause: the Kronos-IsInWorld-race ban defense (`Server/PacketHandlers/NPCHandler.HandleTrainerBuySpell`) speculatively removes the predecessor rank from `CurrentPlayerKnownSpells` on every trainer buy, and `HandleLearnedSpell` deliberately left it removed on a confirmed learn. That matched Kronos's behavior for genuine supersede chains (Stealth, profession tiers — the one SMSG_SUPERCEDED_SPELLS in the log corpus is Journeyman First Aid) but not for downrankable chains: Kronos keeps lower ranks known server-side (proven by native 1.12 downranking working), so the cast-block-unknown-spells guard was false-positive blocking legal casts. `SpellRankChain.csv` covers every 1.12 name+rank chain, so all downrankable class spells were affected, not just racials; the racial surfaced it because downranking Shadowguard (cheaper refresh) is routine.

**Change:** The trainer-buy predecessor bookkeeping is extracted into four pure operations on `GameSessionData` (the attack-stop pattern): `ApplyTrainerBuyPredecessorRemoval` (buy, from Server/NPCHandler), `ApplyLearnedSpellKnownState` (learn, from Client/SpellHandler — the behavioral change: a confirmed learn for the pending buy now restores the removed predecessor, new always-on event `spell.trainer_buy.predecessor_restored_on_learn`), `ApplySupercededSpellKnownState` (supersede, unchanged semantics: remove + confirm-without-restore), `ApplyTrainerBuyFailedKnownState` (explicit failure, unchanged semantics incl. the non-matching-failure clear-without-restore fail-safe). All supersede orderings stay ban-safe: SUPERCEDED-first clears the pending state so the learn never restores; LEARNED-first restores transiently and the following SUPERCEDED's unconditional remove wins; the Twizzy no-response race (the autoban the defense exists for) confirms nothing, so the removal stands and the cast guard keeps blocking.

**Verification:** 11 truth-table tests (`TrainerBuyPredecessorRestoreTests`) covering every ordering: downrank restore, both supersede arrival orders, the no-response ban case, both FAILED id forms (real + learn-wrapper), non-matching FAILED fail-safe, unrelated learn/supersede mid-window, unknown-predecessor buy, single-slot pending re-buy. Double red-proof: neutering the restore fails exactly the 3 restore tests; neutering the supersede pending-confirm fails exactly the ban-critical SUPERCEDED-then-LEARN test. Suite 865/865. Live-verified 2026-08-14 both directions on Kronos: pre-fix build repro'd the lockout (`spell.cast.blocked_unknown_spell`), post-fix build restored (`spell.trainer_buy.predecessor_restored_on_learn`, lower rank casts). Remaining field check: train a genuine supersede tier (First Aid book/Stealth-style) and confirm the old tier stays gone.

## 2026-08-18 - Post-kill upstream CMSG_ATTACK_STOP: end the server/client attack-state split at every kill

**Issue:** The ghost-swing preempt (#450/#452) tells the modern client its melee ended the instant its victim dies (SMSG_PARTY_KILL_LOG -> synthetic SMSG_ATTACK_STOP NowDead) - but nothing tells the legacy server. The modern client treats auto-attack as server-authoritative and, told it stopped, never sends CMSG_ATTACK_STOP; Kronos does not stop the killer's swing on victim death either, so the server keeps swinging at the corpse until its next swing tick refuses it: legacy SMSG_ATTACKSWING_DEADTARGET, forwarded as AttackSwingError(DeadTarget), 1.4-3.5s after essentially every kill (26 swing errors across ~26 kills in modern_42597_1787075164.pkt, 2026-08-18). For those seconds server and client disagree about whether the player is attacking - the exact window where the post-kill stuck-highlight family clusters. In the capture's fatal window (11:09:16-11:09:20): Execute kill -> rage zeroed -> target auto-clear -> live add selected -> zero c2s casts AND zero c2s attack commands despite /targetenemy+/startattack+/cast macro presses (rage explains the silent casts; nothing wire-side explains a silent /startattack) -> DeadTarget error lands mid-window -> dead 3.9s later. The session's earlier replica death window WITHOUT a straggler produced no stick report, and the 08-03 permanent sticks (eat-context) sit 20-28s from any kill or swing error - this change targets the kill-window desync class only.

**Change:** `World/Client/PacketHandlers/CombatHandler.cs` (`HandlePartyKillLog`): when the settled-attack preempt fires, also send the legacy server the CMSG_ATTACK_STOP a real 1.12 client would have produced, so both sides agree the melee ended (gated on new `PreemptAttackStopUpstream`, default on, `Configuration/Settings.cs` - kill switch restores the client-only preempt). `GameSessionData` gains a bounded pending set (`RecordSyntheticUpstreamAttackStop` / `TryConsumeSyntheticUpstreamStopEcho`, pure operations): Kronos echoes the stop naming the corpse (wire-verified via the retarget stops at +443.6/+444.0 in the same capture), and `HandleAttackStop` consumes that echo by EXACT victim match BEFORE the armed-preempt consume and the `ApplyLocalPlayerAttackStop` bookkeeping - forwarding it would hand the client a duplicate stop, and running the bookkeeping could tear down a swing handshake the player re-started within the echo RTT (the 2026-08-13 empty-victim wedge family). Empty-victim stops always fall through unchanged (they can be real CC/death/refusal stops). A pending echo is retired by the server's own SMSG_ATTACK_START naming the same victim (`InvalidateSyntheticUpstreamStopEcho`, `HandleAttackStart`): mangos-family cores reuse a static spawn's low guid across respawns and a player victim's guid never changes, so an echo that never came must not be left to swallow a genuine later stop on the re-engaged unit (review hardening, 2026-09-05). Diagnostics `combat.attack_stop_upstream_synth` / `combat.attack_stop_upstream_echo_swallowed` are DebugOutput-gated per the diagnostics policy.

**Verification:** 11 tests (`AttackStopUpstreamEchoTests`): exact-once consume; wrong-victim, empty-victim and nothing-pending negatives; record-empty ignored; FIFO bound eviction; the full kill -> re-engage -> echo sequence leaving the new swing handshake untouched; the no-pending disjointness case (PreserveTargetSwitch unchanged); and the ATTACK_START retirement (same victim retired, other victim untouched, no-op cases). Red-first: the suite fails to compile without the primitives, stubbing the consume to always-false fails 5/8, and a no-op invalidate fails the retirement test. Suite 972/972 (2026-09-05, on the v5.2.1-beta.1 tip). Field gate (DebugOutput on): grind kills - expect `combat.attack_stop_upstream_synth` on each settled kill, `combat.attack_stop_upstream_echo_swallowed` ~200ms later, and the per-kill ATTACKSWING_DEADTARGET stragglers to disappear from PacketsLog; `PreemptAttackStopUpstream=false` restores today's wire behavior.

## 2026-08-19 — Observed-caster CastID pairing: predecessor's echo can no longer kill the successor's bar; killed-then-fired GOes recover their CastID (#484, #485)

**Issue:** Two defects in the observed (non-local, non-pet) caster cast tracker, both surfaced by a one-line field report ("certain player castbars are cancelling/interrupting as soon as they start") and quantified against the 15-session / 1.31 GB Mirasu corpus (2026-08-04→16). (1) #484: `OtherCasterActiveCastIds` was a single slot per (caster, spell); a rapid same-spell recast overwrote the predecessor's CastID, so the predecessor's late cancel broadcast — Kronos delivers it 0–554 ms AFTER the superseding SPELL_START (heal-snipe / chain-cast spam) — popped the SUCCESSOR's ID: the terminator was stamped with the new cast's identity and the synthesized SMSG_SPELL_INTERRUPT_LOG + SMSG_CANCEL_SPELL_VISUAL dismissed the new bar 0–1 ms after it appeared (9 corpus instances: Healing Touch 10181, Shadow Bolt 11660, Greater Heal 9875). The local-player path already fixed this exact shape with a per-spell FIFO (`_playerForwardedStartCastIds`); the observed path never got it. #471's live-cast dedup bypass makes the mis-forward MORE likely in exactly this window, so the FIFO is its missing prerequisite. (2) #485: Kronos broadcasts SMSG_SPELL_FAILED_OTHER for casts it then COMPLETES (killed-then-fired: 536 of 16,704 observed-player cast-time casts, 18 casters — one Frostbolt-spamming mage alone 439); the terminator popped the tracked entry, so the following SPELL_GO minted a fresh CastID the client never saw start.

**Change:** `GlobalSessionData.cs`: the single-slot map becomes a short per-(caster, spell) FIFO (`_observedLiveCastIds`) with packet-paired rules derived from the server running at most ONE live cast per unit — a terminator pairs with the OLDEST tracked entry (`TryPairObservedTerminatorCastId`, reporting `pairedLiveCast=false` when it consumed a superseded predecessor), a GO pairs with the NEWEST (`TryPairObservedGoCastId`) and purges anything older (the predecessor's echo window provably closes at the successor's GO, so no zombie can outlive one cast cycle); a START keeps only the direct predecessor alongside the new cast. The ID a terminator consumed is stashed (`_observedTerminatedCastIds`, invalidated by any same-key START or GO) and `TryRecoverTerminatedObservedCastId` lets a killed-then-fired GO re-use it, so START/terminator/GO reference one cast. `World/Client/PacketHandlers/SpellHandler.cs`: both terminator handlers (`HandleSpellFailedOther`, `HandleSpellFailure`) gate the interrupt-kit synthesis on `pairedLiveCast` — those packets are caster-addressed (no cast identity on the wire), so when the terminator consumed a predecessor's entry they would have dismissed the successor's on-screen bar; the FAILED_OTHER itself still forwards with the predecessor's CastID for the combat log. New always-on field `pairedLiveCast` on `spell.failed_other.routed` / `spell.failure.routed` (corpus sweepability, #477 precedent); new DebugOutput-gated `cast.observed_go_after_terminator` marks each killed-then-fired recovery. `ResetInFlightCastState` clears both structures. Single-live-cast killed-then-fired (the mage's 439) is NOT fixable proxy-side without holding packets — the bar still flickers; #485 stays open for the Kronos-side question. Blast radius: observed casters only; local player, local pet, and the fallback deterministic-seed path are bit-for-bit unchanged; with no recast-overlap the FIFO degenerates to the old single-slot behavior exactly.

**Verification:** 11 new tests (`ObservedCastIdPairingTests`) driving the pairing methods directly: the #484 defect shape (echo consumes predecessor, not live cast; GO still pairs the live cast), legit single-cast interrupt unchanged, double-echo residual pins today's outcome, GO purge, killed-then-fired recovery + stash invalidation by START and by GO, zombie hygiene on third START, key independence, reset. Existing dedup suite adapted to the new API with intent unchanged (8/8). Double red-proof: reverting the terminator to newest-pop single-slot semantics fails exactly the 3 pairing tests; neutering the stash recovery fails exactly the killed-then-fired test. Suite 946/946. Field gate: in the next corpus, `spell.failed_other.routed pairedLiveCast=false` should appear on heal-snipe clusters with the successor's bar surviving, and killed-then-fired becomes directly sweepable as terminator castIdCounter == following GO castIdCounter.
## 2026-08-19 — Log schema: local-player CAST_FAILED terminator breadcrumb (#485 self-side measurement)

**Issue:** The forwarded `SMSG_CAST_FAILED` in `HandleCastFailed`'s dequeue path is the packet that dismisses the LOCAL player's own cast bar, and it was the one client-bound terminator with no log event — observed casters log `spell.failed_other.routed` / `spell.failure.routed`, the local path logged nothing. Consequence: the #485 killed-then-fired analysis (bar dismissed, cast fires anyway; 536 observed-player instances in the 12-day corpus) could not be run for our own casts — Kronos's non-terminal failure broadcasts reach the local caster too (vanilla `SendMessageToSet(true)` includes self), and whether they ever flicker the local bar is unmeasurable from every field log we have.

**Change:** `World/Client/PacketHandlers/SpellHandler.cs` (`HandleCastFailed`, dequeue-forward path): DebugOutput-gated `cast.failed.routed` emitted alongside the forwarded CastFailed — spell_id, raw + effective reason (captures DontReport rewrites), stamped cast_id_low (after identity-pinning), was_started, movement_suppressed. Gated per the diagnostics rubric (fires on every real local cast failure — normal flow, not an unexpected-edge signature). No behavior change; log-only.

**Verification:** Build clean, suite 935/935 (log-only change, no new tests per #463/#477 schema precedent). Field use: with DebugOutput on, a local killed-then-fired would appear as `cast.failed.routed was_started=true` followed by a same-spell `spell.cast phase=go` for the local player — the exact sweep already run for observed casters in #485. *(2026-08-23 rebase over the #491 frame hold: emitted on the immediate-delivery path only — a held dup's later delivery is logged by `cast.fail.dup_flushed`, and a `was_started=true` failure is never held, so the killed-then-fired sweep population keeps delivery-accurate timestamps.)*
