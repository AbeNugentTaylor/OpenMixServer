# StemImport

Fills OpenMix's `samples` folders from a stem library you supply, converting to Ogg Vorbis.

OpenMix's song patches (`.fusion`) name each stem they play (`../samples/Superfreak_SAX_Am_132.mogg`), and
OpenMix plays a plain `.ogg`/`.wav` of the same name from that folder (see `docs/GETTING_STARTED.md`). This
tool finds a file with that name in your library (loose, or inside `.7z`/`.zip`/`.rar` archives, in any
subfolder such as `Major Loops`), converts it with FFmpeg and puts it in place. Only the stems OpenMix asks for
are extracted, and stems already there are left alone (use `--force` to replace them).

Needs 7-Zip and FFmpeg:

```
winget install -e --id 7zip.7zip
winget install -e --id Gyan.FFmpeg
```

Then, from the repo folder (open a new window after installing FFmpeg):

```
dotnet run --project tools\OpenMix.StemImport -- --library "C:\path\to\library" --dry-run
dotnet run --project tools\OpenMix.StemImport -- --library "C:\path\to\library"
```

Names match exactly first (any case), then on letters and digits only (`BangarangPerc_6` ⇄ `Bangarang Perc 6`).
Folders starting with `` `OBB `` or `` `BNK `` are skipped unless you pass your own `--skip` list. A report of
loose matches and stems not found is written next to the content folder (`stem-import-report.txt`).

Use audio you made or otherwise have the right to use.
