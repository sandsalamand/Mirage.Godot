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

The example use symlinks to include the Mirage.Godot scripts in the 2nd project. 

To clone this repo with those symlinks run as administrator:
```sh
git clone -c core.symlinks=true git@github.com:James-Frowen/Mirage.Godot.git
```

If downloading without symlinks (like from zip file) then you will need to manually copy (not move) the files from `src/Mirage.Godot/Scripts` to `src/Mirage.Godot.Example1/Mirage.Godot`

### Codegen 
when developing the code gen locally you might want to add this step to the start of PostBuild targets so that it will rebuild the codegen project before running it
```xml
    <Exec Command="dotnet build $(ProjectDir)/../Mirage.Core/Mirage.CodeGen/Mirage.CodeGen.csproj -c Release" />
```
