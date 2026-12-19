# Lilith game integration

This folder contains the shared game plugin source. It provides the
game-side conversation bridge, voice and dialogue presentation, character
interaction, and the Old Maid and chess minigames. AI service requests are
handled through the local Runtime and Hermes integration.

Default shortcuts are F6 for voice input, F7 for text input, F10 for conversation
history and F8 to stop; players can change them in Control Center. Match events
and the latest position can accompany ordinary and proactive conversation.

For the Windows Mono player, use the [Mono build entry](../LilithMono/README.md).
It builds the plugins and matching preloader against your game installation.
Building this folder's project directly targets the legacy IL2CPP player.
See the [build guide](../../BUILDING.md) for both build paths.
