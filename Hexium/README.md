# RAM Meter

Shows roughly how much memory each mod in your load order uses, with one console command.

## Usage

Open the console (F5) and type:

- `memreport`: the 10 mods using the most memory
- `memreport <number>`: the top N mods, e.g. `memreport 25`
- `memreport all`: every mod

Mods are sorted by Total. The same table is also written to `LogOutput.log`. Run it after loading into a world for the most complete numbers, since many mods load their assets at the main menu or when a world loads.

## What the columns mean

| Column | Meaning |
|---|---|
| Total | Memory the game gained while the mod started up, plus its textures and meshes |
| Textures | Textures the mod created or loaded since launch: estimated size (count) |
| Meshes | 3D meshes the mod created or loaded since launch: estimated size (count) |
| Bundles | Asset bundle files the mod opened: file size (count) |

The first line shows the game's total memory and the .NET (managed) memory.

## How accurate it is

These are estimates. Neither Unity nor .NET records which mod owns which memory, so RAM Meter works it out:

- **Startup memory** (part of Total) is the memory change between one mod starting to load and the next. Anything else happening at that moment is counted too, and work a mod does later is not.
- **Textures and meshes** are credited to the mod whose code created or loaded them. Their size is calculated from resolution, format and vertex count. Textures mostly live in video memory, not RAM. Assets a mod loads through a library such as Jotunn are credited to the mod, not the library.
- **Total can count something twice.** A texture a mod loads while starting up is in both its startup memory and its Textures.
- Assets loaded asynchronously, and data mods keep in ordinary .NET objects, are not split per mod; they show up only in the totals.

RAM Meter loads before every other mod so it can measure their startup. If another mod forces itself to load first, its startup memory isn't measured, so its Total only includes textures and meshes.

## Install

Requires BepInExPack for Valheim. Put `RAMMeter.dll` in `BepInEx/plugins`. Client-side only.
