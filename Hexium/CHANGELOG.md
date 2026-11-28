### 1.1.0

- Replaced the Startup column with a Total column (startup memory + textures + meshes); the report is sorted by it
- `memreport` shows the top 10 mods, `memreport <number>` the top N, `memreport all` every mod
- The log gets the same lines as the console, so plain `memreport` no longer prints the full table in the BepInEx console window

### 1.0.0

- Initial release: `memreport` console command with per-mod startup memory, textures, meshes and asset bundles
