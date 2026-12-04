# Vendored Godwoven rules

This directory is a pinned copy of the pure C# match engine from the private client repo [shababtoha/myth](https://github.com/shababtoha/myth). `PIN` records the commit. The server compiles these files in `src/Godwoven.Rules` together with the same Unity stubs the client's `dotnet test` project uses, so the server does not need the Unity editor.

`Runtime/` is `Assets/Godwoven/Runtime` minus the presentation files that `tests/Godwoven.Rules.Tests/Godwoven.Rules.Tests.csproj` already excludes (`BoardController*`, views, graphics, and the `*PresentationChecks*` files). `Stubs/` is `tests/Godwoven.Rules.Tests/Stubs`. `UnityEditorStubs.cs` is kept for the sync, and the server project does not compile it, because it references the client's YAML test loader. `BattleCardCatalog.cs` is the client's catalog type. `content/` is the battle catalog asset plus every `Cards/**/*.asset` and its `.meta`, which is what the server loads into decks.

Refresh from a local myth checkout (the owner keeps that tree at `E:\Godwoven`):

```powershell
.\scripts\sync-rules.ps1 -Myth "E:\Godwoven"
```

```bash
scripts/sync-rules.sh /path/to/myth
```

The script rewrites `PIN` from that checkout's HEAD. Review the diff and run `dotnet test` before committing. A full git submodule was not used: myth is private, the Unity project is large, and this server's CI has to build without a token that can read myth.
