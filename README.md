# Mirage.Godot

High level c# Networking for [Godot](https://godotengine.org/) based on popular open source Unity networking solutions [Mirror](https://github.com/MirrorNetworking/Mirror) and [Mirage](https://github.com/MirageNet/Mirage)

Video Demo of example project: https://youtu.be/Ty55PZWtsJI

## Features

- Multiple Transport support. Use built in UDP transport, the optional Steam or WebSocket (browser) transports, or add your own to work with other services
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

### WebSocket transport (optional)

`src/Mirage.Godot.WebSockets/Scripts` holds a WebSocket transport (`WebSocketSocketFactory`, namespace
`Mirage.WebSockets`), for players in a browser: a web export can't use UDP or Steam. It uses only Godot's own
`WebSocketPeer` and `TCPServer`, polled on the main thread like the UDP socket (no threads, no JavaScript plugin), so the
same code runs in a browser (as a client), in desktop builds and on headless servers (as a server or a client). To use
it, set the property before the import and sync again:

```xml
<PropertyGroup>
  <MirageWebSockets>true</MirageWebSockets>
</PropertyGroup>
<Import Project="ThirdParty/Mirage.Godot/build/Mirage.Godot.targets" />
```

It's copied to `Mirage.Godot/WebSockets/`. Add a `WebSocketSocketFactory` node and make it the `SocketFactory` of the
NetworkManager, NetworkServer and NetworkClient.

- **Addresses.** A server listens on `BindAddress` (`*`: every address, IPv4 only where the OS has no IPv6) and `Port`
  (7778). `NetworkClient.Connect(address)` takes a full URL, `ws://host:port/path` or `wss://...`, used as it is, or a
  bare host name or IP address, which becomes `ws://` (`wss://` with `UseTls`) + host + port + `Path`.
- **TLS.** A page served over https can only open `wss://`. The usual setup is a reverse proxy (nginx, Caddy, a cloud
  load balancer) that terminates TLS in front of a plain `ws://` server; or give the server `TlsCertificatePath` and
  `TlsKeyPath` (PEM). `AllowUnsafeTls` lets a client accept a self-signed certificate, for testing only.
- **No reliable layer.** WebSocket is reliable and ordered, so the factory is a `SocketFactory.ReliableTransport`:
  NetworkServer and NetworkClient run Peer with `Config.DisableReliableLayer` (`NoReliableConnection`: no acks,
  resends or fragments). Each tick's messages go out in batches of up to `PacketSize` bytes (16384; every peer must use
  the same value), one WebSocket message each. Unreliable and notify messages are sent reliably, and every message, on
  any channel, must fit one packet: `PacketSize - 3` bytes. Both ends of a connection use the same socket, so they agree.
- **Disconnects are prompt.** A client that disconnects, or whose page closes or process dies, is gone from the server
  within a tick or two, and so are a server's clients when it stops or dies; Mirage's timeout (`Config.TimeoutDuration`)
  only matters for a network that drops everything silently. Reasons: the other side's own reason when it disconnected
  (`RequestedByRemotePeer` for a normal disconnect or a closed page), `DisconnectReason.ConnectionLost`
  (`ClientStoppedReason.ConnectionLost`) when the connection just ended. Connecting where nothing listens, to a host DNS
  can't find, or with a failed TLS or WebSocket handshake fails at once with `RejectReason.ConnectFailed`
  (`ClientStoppedReason.ConnectingFailed`). On the server, `NetworkPlayer.Address` is a `WebSocketEndPoint` with the
  client's IP address and port (behind a reverse proxy, the proxy's).
- **Limits.** A connection that doesn't read (a stalled tab) is disconnected, and the reason logged, once
  `SendBufferSize` (1 MB) is queued for it beyond what the OS took. A server drops TCP connections that haven't finished
  connecting (WebSocket handshake and Mirage's connect) within `HandshakeTimeout` (5 s), and refuses new ones while
  `MaxPendingHandshakes` (32) are pending. A browser drops what doesn't fit `ClientReceiveBufferSize` (4 MB) between two
  frames; the socket notices and disconnects instead of carrying on with messages missing.
- **Connect time.** Mirage gives up connecting after `Config.MaxConnectAttempts` x `Config.ConnectAttemptInterval`
  (2.5 s by default), and over WebSocket that includes the TCP, TLS and WebSocket handshakes. That's plenty on a LAN;
  for players far from the server, raise `MaxConnectAttempts` (the factory's own `ConnectTimeout`, 10 s, applies too).
- **One socket per Peer.** A server's Peer runs one socket, so Steam and WebSocket players can't join the same server
  unless it runs a second NetworkServer for the other socket.

On the wire: one binary WebSocket message per Mirage packet, after a 2-byte sequence number the receiver checks (a
browser drops messages when its buffer is full, and without its reliable layer Mirage would not notice); a side whose
Mirage disconnects a connection sends the disconnect, waits for the other side to close the WebSocket, and closes it
itself after 2 s with code 4000 + the disconnect reason (4100 + the reject reason for a rejected connection), so the
reason gets through even if the packet can't be read. `WebSocketProtocol` in `WebSocketConnection.cs` has the details.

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

### Tests

`src/Mirage.Core/Mirage.SocketLayer.Tests` tests the socket layer without Godot (the reliable layer's resends, and
`NoReliableConnection` through two Peers): `dotnet test src/Mirage.Core/Mirage.SocketLayer.Tests`. The transports and
the Godot side are tested by the game that uses this repository, in its headless multi-process harness.

### Codegen

The example imports `src/Mirage.Core/Mirage.CodeGen/build/Mirage.Weaver.targets`, like a game: every build builds
Mirage.CodeGen and weaves the example's assembly, and a change to the weaver recompiles and reweaves it, so working on
the weaver needs no extra build step.
