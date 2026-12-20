# Mirage.Godot

High level c# Networking for [Godot](https://godotengine.org/) based on popular open source Unity networking solutions [Mirror](https://github.com/MirrorNetworking/Mirror) and [Mirage](https://github.com/MirageNet/Mirage)

Video Demo of example project: https://youtu.be/Ty55PZWtsJI

## Features

- Multiple Transport support. Use built in UDP transport or add your own to work with other services
- RPC calls via attributes
- SyncVar to sync fields without any extra code
- Automatic serialization
- Spawn Objects other the network
- Object ownership. Allows the client to have control over object and automatically sync changes to other clients

## Docs

Documentation for the unity version of Mirage can be found at [https://miragenet.github.io/Mirage/](https://miragenet.github.io/Mirage/). Most of the same concepts will apply to the Godot version.

## Install

Requirements:
- .NET 8 SDK or later: https://dotnet.microsoft.com/en-us/download
- A C# Godot project. [This page](https://docs.godotengine.org/en/stable/tutorials/scripting/c_sharp/c_sharp_basics.html) goes over the basics for using C# in Godot.

Mirage lives in one place, this repository, and each game includes it as a git submodule. It can sit anywhere in or
next to the game; the commands below put it in `ThirdParty/Mirage.Godot`. Godot skips it: its root holds a `.gdignore`.

1) In the game's folder, add the submodule:
   ```sh
   git submodule add -b homunculus https://github.com/sandsalamand/Mirage.Godot.git ThirdParty/Mirage.Godot
   ```
2) Import Mirage at the end of the game's `.csproj`, before `</Project>`:
   ```xml
   <Import Project="ThirdParty/Mirage.Godot/build/Mirage.Godot.targets" />
   ```
   It references Mirage.Logging and Mirage.SocketLayer, runs the weaver after every compile, sets `AllowUnsafeBlocks`,
   and keeps this repository's sources out of the game's compile. `build/Mirage.Godot.targets` lists the options.
3) Copy Mirage's Godot scripts into the game:
   ```sh
   dotnet msbuild YourGame.csproj -t:SyncMirageRuntime
   ```
   Godot only loads scripts from inside the project, so they're copied to `Mirage.Godot/Core_Scripts/`. Commit them
   with the game. Every build checks the copies and fails with `MIRCOPY01` if they differ from the submodule, so
   change Mirage here, never in a game's copy.

Someone cloning the game then needs `git clone --recurse-submodules`, or `git submodule update --init --recursive`
after a plain clone.

### Updating a game to a newer Mirage

```sh
git submodule update --remote ThirdParty/Mirage.Godot
dotnet msbuild YourGame.csproj -t:SyncMirageRuntime
```

Commit the submodule and the copies together. Each game pins its own Mirage commit, so a change made here reaches a
game only when that game updates.

### Steamworks transport (optional)

`src/Mirage.Godot.Steamworks/Scripts` holds a Steam transport (`SteamworksSocketFactory`, namespace
`Mirage.SteamworksSocket`). To use it, set the property before the import and sync again:

```xml
<PropertyGroup>
  <MirageSteamworks>true</MirageSteamworks>
</PropertyGroup>
<Import Project="ThirdParty/Mirage.Godot/build/Mirage.Godot.targets" />
```

It's copied to `Mirage.Godot/Steamworks/` and checked like the rest. The game supplies what it depends on: a
Steamworks.NET reference, the [GDTask](https://github.com/fractural/GDTask) addon (`Fractural.Tasks`), the native
`steam_api` library next to the build, and Steam's initialization (`SteamAPI.InitEx` and `SteamAPI.RunCallbacks`,
eg in a SteamManager autoload).

## Code Generation

Mirage.Godot uses Mono.Cecil to modify the compiled game assembly (the weaver), which lets features like RPCs and
SyncVars be fast and easy to use. `build/Mirage.Godot.targets` runs it after every compile, through
`src/Mirage.Core/Mirage.CodeGen/build/Mirage.Weaver.targets`: it weaves the assembly in `obj/`, so builds, exports
and the debugger all see the same woven code. That file lists its options, eg `-p:MirageWeaverEnabled=false`.

`Mirage.CodeGen.csproj` references `Mirage.Godot.csproj` to find Mirage types, but when it runs it uses the types
inside the game's assembly.

## Development

`src/Mirage.Godot.Example1` is the example project, a Godot 4.5 C# project. It compiles Mirage's Godot scripts through
the symlink `src/Mirage.Godot.Example1/Mirage.Godot` (to `src/Mirage.Godot/Scripts`), so a change to Mirage shows up in
the example right away. Git creates the symlink by default on Linux and macOS. On Windows it needs Developer Mode or an
administrator shell, and:
```sh
git clone -c core.symlinks=true -b homunculus https://github.com/sandsalamand/Mirage.Godot.git
```

Without symlinks (eg from a zip file), copy (not move) the files from `src/Mirage.Godot/Scripts` to
`src/Mirage.Godot.Example1/Mirage.Godot`.

### Running the example

Open `src/Mirage.Godot.Example1/project.godot` in Godot 4.5 (.NET); it builds when you run it, or build it with
`dotnet build src/Mirage.Godot.Example1`. To play with two windows, enable multiple instances in Debug > Customize Run
Instances and set it to 2, run, then press Start Host in one window and Start Client in the other (Start Server runs a
server without a player of its own). The client connects to 127.0.0.1:7777. WASD moves your player.

- `Scenes/World1.tscn`, the main scene: 3D players synced with `NetworkTransform3D`, and mobs the server spawns.
- `Scenes/World2.tscn`: 2D players with `NetworkTransform2D`. They have no controls, so it only shows spawning.
- `Example2d/Scenes/World2d.tscn`: a 2D player and cubes the server moves, synced with `SyncPositionSystem`.

### Codegen

The example imports `src/Mirage.Core/Mirage.CodeGen/build/Mirage.Weaver.targets`, like a game: every build builds
Mirage.CodeGen and weaves the example's assembly, and a change to the weaver recompiles and reweaves it, so working on
the weaver needs no extra build step.
