# MGS Delta Trainer

Run `bin\out\MGSDeltaTrainer.exe` before or after starting the game. It waits for the game, attaches, and speaks through the MGS Delta accessibility mod's voice. If that mod isn't installed, it uses the Windows voice.

Keys (Num Lock on; they work only while the game or the trainer window is in front):

| Key | Cheat |
|---|---|
| Numpad 1 | Invincible: the game's own debug no-damage switch, and life kept full |
| Numpad 2 | Infinite ammo: every weapon's ammo and loaded rounds held at the highest they've been |
| Numpad 3 | Invisible: the game's debug "enemy eyes off" switch, so guards can't see you (they can still hear you) |

Closing the trainer turns everything back off in the game.

`bin\out\trainer.log` records the addresses it found, and the weapon table each time infinite ammo is turned on.

## How it finds things

The remake runs the original MGS3 logic underneath. The addresses come from byte signatures in `MGSDelta-Win64-Shipping.exe`. If a game patch moves a function, the trainer says which cheat it can't find.

- life: `GetGMPlayerLifeSafe`, the GM block pointer. Life is at +0x7B4 and max life at +0x7B6.
- invincible: a debug flag word. The damage code returns early while bit 0 or 1 is set, and the trainer sets bit 0.
- invisible: the debug enemy-eye int. While it's nonzero, the guards' sight checks are skipped.
- ammo: the legacy weapon table, 0x83 weapons of 0x58 bytes each. Ammo in total is at +0x28 and loaded rounds at +0x2C.
