# Editor support

[Русская версия](editors.ru.md) · [Shell channel](https://github.com/EpicMorg/HammerShell/blob/master/docs/shell-channel.md)

Hammer-MCP recognises the editor by the hash of its exe/DLL and looks it up in the
[build registry](../src/registry/hammers.json) (199 builds). What it can do then depends on the editor:

- **Shell edits**: create / change / delete entities through Hammer's [shell channel](https://github.com/EpicMorg/HammerShell/blob/master/docs/shell-channel.md).
- **Menu commands**: Save, Undo, Redo, Run Map, Check for Problems as `WM_COMMAND` messages to the main window.
- **Adapter**: the optional DLL loaded into Hammer on *Connect adapter* (never into a game, Source 2 or an unknown
  build). It adds the *MCP* menu (pause, pending changes, chat) and reads the live selection and 3D camera; on Source 1 it can also move the camera.
- **Selection / Camera**: what is selected right now, and where the 3D view looks (needs the adapter and a memory
  layout for the exact build).
- **Map files**: reading the saved map, Hammer's autosaves, game configs, FGDs and compile logs. This works for every
  editor below.

● checked live · ○ found statically (offsets or ids derived from the binaries, not yet run) · — not available

| Editor | Builds | Shell edits | Menu commands | Adapter | Selection | Camera |
| --- | ---: | :---: | :---: | :---: | :---: | :---: |
| Hammer++ 8867–8873, x86 and x64 | 41 | ● | ● | ● | ● | ● |
| Hammer++ 8846–8866, x86 and x64 | 78 | — | ● | ● | ● ¹ | ● |
| Source Level Editor 2.104–3.129 (all GitHub releases) | 8 | ● ² | ● ² | ● ² | ● ² | ● ² |
| Stock Hammer, 2013 branch and newer: SDK 2013 SP / MP, HL2, TF2, CS:S, HL1 Source, GMod, ZPS, Portal Prelude RTX, dedicated server; x86 and x64, December 2026 updates included | 22 | ● | ● | ● | ● | ● |
| Stock Hammer, older branches: Episode One, Orange Box, Source 2007 / 2009, L4D, L4D2, Alien Swarm, Portal 2, CS:GO, Insurgency, Nuclear Dawn, PVKII, Kayf-Life and others | 18 | ○ ³ | ○ ³ | ○ ³ | ○ ³ | ○ ³ |
| Psycho-A's SDK repack (old SDK Hammers) | 8 | ○ | ○ | ○ | ○ | ○ |
| Slammin' Hammer 5.2, Black Mesa Hammer (2025) | 2 | ○ | ○ | ○ | ○ | ○ |
| Black Mesa Hammer (November 2026) | 1 | ● | ● | ● | ● | ● |
| Strata Hammer (Portal: Revolution), x64 | 1 | — | ○ | — | — | — |
| Strata Hammer (Portal 2: Community Edition), x64 | 1 | ● | ● | — | — | — |
| Source 2 Hammer (CS2, Dota 2) | 3 | — | — | — | — | — ⁴ |
| GoldSrc: Valve Hammer Editor 3.4 / 3.5 and its mods (CSM, Neo, Neon) | 7 | — | ● | ● | ● | ● |
| GoldSrc: Worldcraft 1.1–3.3 | 7 | — | ○ ⁵ | ● ⁵ | ● ⁵ | ● ⁵ |
| J.A.C.K. / Jackhammer, x64 | 2 | — | — | — | — | — |

¹ Live-checked on 8862, 8849 and 8846 x86 (8846–8849 keep the selection in a block vector).
² Live-checked on 3.129; the other releases share its layouts by static analysis, and the adapter is off for them.
³ Nuclear Dawn is checked live (all five); in Kayf-Life the adapter, selection and camera are. Portal 2 (through its Authoring Tools) is checked
live: shell, adapter, selection, camera, wheel; its selection list is a block vector, like Hammer++ 8846–8849.
Insurgency (2018), L4D1, L4D2,
Alien Swarm and Reactive Drop are checked live too (shell, adapter, selection with faces, camera, wheel); Portal 2,
Insurgency, Alien Swarm and Reactive Drop keep the selection in a block vector. L4D1's title shows only the file name,
so shell edits find the map only in a game config's map folder.
On CPUs with many logical cores (32 here) the L4D-branch Hammers (L4D1, L4D2, Alien Swarm, Reactive Drop) fail with
"Out of thread ids … MAX_THREADS_SUPPORTED" or hang: `tier0` has 31 thread slots and the engine starts one pool thread
per logical CPU. `-threads N` does not help; limiting the launcher's affinity helps only L4D1/L4D2 and not reliably.
What works is a `tier0.dll` that reports fewer CPUs (we checked with a local, temporary patch to 16, restored
afterwards; a modified `tier0.dll` must never be used to play online). The Episode One SDK Hammer (2007) crashes on start outside the old SDK Launcher
(stack overflow in its Steam file system), so it is not checked live.
⁴ Source 2: maps are read from `.vmap` files, and the unsaved state of the open map through the game's developer
console (VConsole2). Opening a map, selecting an entity by id and reading the selection work without injection.
Live-checked on CS2 and Dota 2; an unfocused Dota 2 answers slowly (5–8 s per call).
⁵ The adapter, selection and camera exist for Worldcraft 3.3 only; it is checked live, Select All included. For
1.1–2.1 only the menu ids are found statically. Worldcraft 3.3 needs its own .rmf test map: it reads neither
.vmf nor the Valve 220 .map written by newer editors.

Live checks so far (each one covers shell edits where the build has the channel, the adapter,
the selection with entities and a brush, the camera and a mouse-wheel step):

- Hammer++: 8873 TF2 x64, 8862, 8849 and 8846 x86 (no shell channel).
- Stock Hammer: TF2 x64, HL2 (2024) x86, Garry's Mod x86 and x64, Counter-Strike: Source x64, Nuclear Dawn; the December 2026
  updates of TF2, Source SDK Base 2013 MP and Garry's Mod, x86 and x64 each; Kayf-Life.
- Older branches: Portal 2, L4D1, L4D2, Alien Swarm, Reactive Drop, Insurgency.
- Black Mesa (November 2026). Portal 2: Community Edition: shell edits only.
- Moving the camera (`look_around`, `hammer_look_at`): Hammer++ 8846, HL2, Black Mesa and the December 2026 builds above.
- Source Level Editor 3.129; Valve Hammer Editor 3.4 and 3.5; Worldcraft 3.3; CS2 and Dota 2 (unsaved state, opening a map, selection by id).

Static rows become live ones as they are checked; the registry records the details per build.

## Notes per editor

- **Hammer++** adds the shell channel only from build 8867 (2024-07-02). The window has the same name as in stock
  Hammer.
- **Stock Hammer** and all its forks (Hammer++, Slammin', Black Mesa, Strata, …) use the same command ids for the key
  menu items, so menu commands work the same way across 152 Source 1 builds.
- **Strata Hammer** has a Qt-based interface; the adapter is never loaded into it. The Portal: Revolution build has no
  shell channel, the Portal 2: Community Edition build has the stock one (checked live: create, change and delete entities).
  Hammer-MCP reads its maps, configs and Run Map sequences.
- **GoldSrc editors** have no shell channel at all; it appeared with Source Hammer 4.x. Hammer-MCP reads `.rmf` /
  `.map` maps, WAD lists and ZHLT / VHLT compile logs.
- **J.A.C.K.** and Jackhammer are separate editors (not Valve code); Hammer-MCP reads their game configs, maps and
  compile settings.
