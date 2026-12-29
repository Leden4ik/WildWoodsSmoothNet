# Wild Woods Smooth Net

[Русский](README.ru.md)

A mod for Wild Woods that makes online co-op smooth. I made it because when I played with a friend, the character of whoever was not the host kept jumping back, froze at times and then walked on by itself and ignored the controls. Many people seem to have this, so I am sharing it.

Tested on game version 0.7.0.

Releases has 0.15.0. Some of the new things need more testing, they are marked below.

## What was wrong

The game runs on Photon Fusion and first tries to connect the players directly. For that it has to learn its public address from Google STUN servers, and where I live (Russia) they do not answer. So a direct connection never came up and the whole game went through the Photon relay in Amsterdam, which adds ping.

Also, when a client's input got lost on the way, the host kept moving the character in the last direction. That is the "walks by itself" part.

## What the mod does

- replaces the Google STUN servers with working ones (Cloudflare, sipnet and others) so that a direct connection can be made
- shows in the top left corner what the connection is (direct or through the relay), ping and its jitter, region, NAT type, the Photon server address and the ping to it, tick and FPS. A client also sees the host's corrections, the host sees lost input for each player and whether they have the mod. F9 hides the text
- the text is in the language chosen in the game settings (all 18 languages of the game) and changes along with it
- if there is no input from a player for a while, the host stops their character instead of walking it on
- the client sends its position to the host and the host accepts it when it is plausible. Knockbacks, teleports and jumps are still up to the host
- the host's corrections fade more smoothly on the client
- every 10 seconds it writes ping, connection type and the number of losses and corrections to BepInEx\LogOutput.log

It is better when both the host and the one who joins have it. If only one has the mod, the game does not break, some of it just does not work.

## What is new since 0.4.0

- a room list. On the online play screen, under quick play, there is a Room list button. It shows open rooms, the difficulty and how many players are in them, and you can pick a region above the list. This does not change the region in the game settings. Only the one who joins needs the mod. Tested, I joined a room in South America through the list
- a client picks up and throws items at once, without waiting for the host. The host still decides, if it refuses, the item goes back. Only the one who joins needs the mod. Tested, works
- fair hits: the host checks a client's hit against the place where the enemy was on the client's screen. Only the host needs it. Played an evening with it, works
- fair dodges: the host holds the damage until the client sees the hit, but no longer than 0.15 seconds. Only the host needs it too. It does hold the damage, but needs more testing
- playing through Steam with the room in Photon: the game itself goes through Steam instead of a direct connection or the relay. The one who joins turns it on, the host must have the mod. If the host does not have it, the game connects as usual. Needs more testing
- Steam only: the room is made without Photon at all, a friend joins by a Steam invitation or by the room code. Both need the mod, and such a room is not visible in quick play or in the room list. Played like this with a friend for 40 minutes, no disconnects. The character sometimes jerked while running, I fixed that in 0.9.1, but it needs more testing
- if the Photon room drops while the players are connected directly, the game goes on. The one whose room drops needs the mod. Needs more testing too
- all of this is switched right in the game, in the settings on the Network tab. By default the connection is the usual one
- at startup the main menu shows a window to pick the connection: three buttons, a text above that tells who the picked option is for and why, and Confirm below. Tick Don't show at startup and the window goes away, you can bring it back in the settings on the Network tab. In 0.13.0 it no longer loses the selection to the menu behind it and is made to work with a gamepad, the gamepad part needs more testing
- the code of a Steam only room can now be typed in full. Before, the field cut it to 5 characters like the game's own codes and the game said the room does not exist. 0.12.0 did not really fix it, 0.13.0 does. Joining by such a code needs more testing
- in a Steam only room every button in the lobby worked twice for the host, so classes were skipped and the skin tabs did not switch. Fixed in 0.13.0
- an enemy stuck behind an obstacle or off the screen is moved to the nearest place with a way to its target. Only the host needs the mod. Needs more testing
- the corner text shows the host's mod version to a client and each player's version to the host, so it is clear when they differ. It works from 0.13.0 on
- once a launch the mod asks GitHub whether there is a newer version and writes about it on the Network tab, and from 0.15.0 on also at the bottom of the main menu and in the connection window. A click opens the download page. It downloads nothing by itself. To switch it off, set Check = false under [Updates] in the config
- the Bloodrage challenge. It is in the game with all its texts and effects, but the developers switched it off: some enemies come enraged and pass it on to others near the wagon. Off by default, the host turns it on in the settings, the others do not need the mod. It shows up from bushcraft level 5. Needs more testing
- fewer jerks for the one who joins. Until the host confirmed a jump or an ability with a cooldown, the game kept turning it back into a run, so the character caught on obstacles and enemies and was pulled back. I found this in the game's code and fixed it in 0.14.0. Only the one who joins needs the mod. Needs more testing. To switch it off, set FixReplay = false under [Smoothing] in the config
- a client puts items into the storage, takes them out and drops them on the ground without a delay too, also when jumping with a load. Only the one who joins needs the mod. Needs more testing
- the room list shows the ping to each region
- a room on a server that did not answer from your network is marked in the room list, and the error window shows the address of that server
- the countdown at the start of a game should no longer go back and show the same number twice for a client. Needs more testing

While the room list is on, it takes the place of the device selection for several players at one computer on the join screen. If you need that, turn the list off in the same settings.

## Installation

1. Download WildWoodsSmoothNet.zip from the Releases page.
2. Unpack it into the game folder, where Wild Woods.exe is. In Steam: right click the game, Manage, Browse local files.
3. Start the game. The connection text appears in the top left corner while you play.

On Steam Deck and Linux also put this into the launch options of the game, otherwise the mod does not load. I have no Deck, so this needs more testing:

```
WINEDLLOVERRIDES="winhttp=n,b" %command%
```

To update, close the game and unpack the new archive over the old one, the settings stay.

The archive already has BepInEx 5.4.23.6, no need to install it separately. If you already have BepInEx, just put WildWoodsSmoothNet.dll into BepInEx\plugins.

After the first start there will be a file BepInEx\config\wildwoods.smoothnet.cfg. There you can turn every part off separately, change the key for the text or its language (Overlay, Language, auto by default).

To remove: delete winhttp.dll, doorstop_config.ini, .doorstop_version and the BepInEx folder from the game folder.

## If you get kicked from the lobby after 3-20 seconds

The mod does not fully cure this for quick play and usual rooms, but I found the cause. Photon picks a game server for every room by itself. When I create a lobby, I always get an address in 80.93.214.x, in quick play there are others too, because there you join somebody else's room. Some of the servers in 80.93.214.x are cut somewhere at my provider: exactly 12 replies get through on any stream, then silence, and the game drops on a timeout. The servers next to them work, so the disconnects look random. The mod's text shows which server the room is on.

What helped was sending 80.93.214.0/24 (UDP is enough) through a VPN, if your router or VPN client can route separate addresses. There is no need to send all of the game's traffic through a VPN, the ping will only get worse.

For South America I had to add 78.111.102.0/24 the same way, the server there did not answer at all. If the room list does not let you in, BepInEx\LogOutput.log will have a Join failed line with the reason and the server address.

The Steam only mode helps too, it does not use Photon servers at all. But that is for playing with a friend, quick play stays as it was.

## Building

You need the Roslyn compiler (csc.dll from the NuGet package Microsoft.Net.Compilers.Toolset, the .NET SDK is not needed, the runtime is enough) and an unpacked BepInEx_win_x64_5.4.23.6.

```
.\build.ps1 -Game "D:\Steam\steamapps\common\Wild Woods" -BepInEx "D:\dl\BepInEx_win_x64_5.4.23.6" -Csc "D:\dl\roslyn\tasks\netcore\bincore\csc.dll"
```

The script builds the dll, makes the archive in release and puts the mod into the game. With -NoDeploy it only builds.

## What is next

First I want to finish checking with a friend everything marked above. Then I want to make enemies fly back from a client's hit at once.

BepInEx is distributed under LGPL-2.1, its source is at https://github.com/BepInEx/BepInEx.
