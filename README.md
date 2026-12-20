# FC 27 DLSS Switch 1.4.3

Switch between DLSS Super Resolution, DLAA and the game's FSR 3 upscaler in EA SPORTS FC 27 on Windows. Use an XInput controller, hotkeys or the tray menu. Offline play only.

## Quick start

1. Close FC 27 and exit any older Switch from the Windows notification area.
2. Extract **FC27_DLSS_Switch-1.4.3.zip**. Place the whole **FC27_DLSS_Switch** folder next to **FC27.exe**. Keep the files subfolder inside it.
3. Run **FC27_DLSS_Switch.exe** before starting the game and accept the Windows administrator prompt. The executable is already built. On NVIDIA systems it checks the included files and adds missing components. On AMD and Intel it uses the game's FSR 3.
4. Start your offline FC 27 session with FC Live Editor. Open the menu with **Ctrl + F4** or the controller shortcut below.

Use the release ZIP, not the automatic GitHub source archive. No BAT file, build tools, ReShade or separate installer are needed.

## Controller

Hold **LT + RT + View** together for about 0.8 seconds. Release the buttons and center the sticks. When the white focus outline appears, move with the left stick or D-pad, press **A** to apply and **B** to close.

If Windows refuses focus, the switch can click its own title bar once and return the pointer. To disable this fallback set ControllerTitleClick=0 in FC27_DLSS_Switch.ini. If the game also reacts, close the menu and check window focus. The controller is not exclusively locked. For a different shortcut set ControllerChord=Bumpers and hold LT + RT + LB + RB.

## Keyboard

| Shortcut | Action |
| --- | --- |
| Ctrl + F4 | Open or close the menu |
| Ctrl + F5 | Toggle upscaling |
| Ctrl + F6 / F7 / F8 / F9 | Ultra Performance / Performance / Balanced / Quality |
| Ctrl + F10 | DLAA or FSR 3 Native AA |
| Ctrl + F11 | Show status |
| Ctrl + F12 | Switch DLSS and FSR 3 on NVIDIA |

The switch remembers the last mode. Edit the INI created beside the EXE and restart the switch to change shortcuts, controller options or display position.

## Requirements and limits

Windows 10 or 11 x64, EA SPORTS FC 27 for PC, FC Live Editor and administrator access. DLSS requires a compatible GeForce RTX GPU. FSR 3 upscaling is available on supported AMD, Intel and NVIDIA hardware. The switch reads and changes the running game's graphics settings in memory. Use it only in offline sessions. Game updates can affect compatibility. If security software blocks the executable, leave protection enabled and review the detection before proceeding.

This release contains no frame generation feature, XeSS, FSR 4, HSF or experimental resource probe. The NVIDIA runtime set includes files with frame generation names. Their presence does not enable frame generation.

## Upgrade and removal

Install in the new FC27_DLSS_Switch folder, separate from the older FC27_DLSS_Mod folder. Keep any earlier backups. Do not run both switches. Existing matching DLLs are reused. If a DLL differs, setup stops and identifies it. Do not overwrite another mod's files. For FSR 3 only, set GPU=Other in the INI and restart.

To remove, exit the game and the switch. If NVIDIA-files-added.txt exists, it lists the DLLs added by this copy and their SHA-256 hashes. Only remove matching, unchanged files if no other software needs them. Keep pre-existing DLLs and any backups. Then remove the FC27_DLSS_Switch folder.

## Changes since 1.3

- Ready-to-run ZIP with first-run setup and integrity checks.
- In-game menu with XInput navigation, controller focus handling and configurable shortcuts.
- Additional graphics-setting checks and verification after switching modes.

The source folder is provided for review and optional development. NVIDIA files are supplied unchanged with their notices in files/licenses. Unofficial community project, unaffiliated with EA, NVIDIA or AMD. Developed with assistance from Claude and OpenAI Codex.
