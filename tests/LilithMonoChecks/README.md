# Mono window and ground regression checks

From the root of a trusted source checkout, run this command with PowerShell 7.4 or later.

~~~powershell
pwsh -NoProfile -NonInteractive -File ./tests/LilithMonoChecks/Test-Physics.ps1
~~~

PowerShell compiles four methods from the checked-out plugin in memory with
LILITH_MONO defined. No game installation, downloads, or player settings are
required. The script stops on the first failure. It also fails if the expected
method declarations cannot be located uniquely in Plugin.cs.

The checks cover visible window edges across seams and gaps, minimum platform
dimensions, partial character visibility, desktop-to-world projection, and
forwarding both character centre coordinates to the game's floor query.
The game API is simulated. This suite cannot verify the game's actual
collision response, the installed plugin, or how a drag feels.

## In-game checks for a compatible local build

1. With cross-screen dragging enabled, place a window on another monitor with
   space above it. Release Lilith slightly above its exposed top edge. Check
   that she lands there and follows the window when it moves slowly.
2. With two vertically stacked, horizontally offset monitors, drag down
   through their shared horizontal span. Release on the lower monitor. She
   should stay there and land on its floor. Repeat with a release above the
   upper floor and check that it supports her again.
3. Move a window partly into a gap in the desktop layout. Only its visible
   top should support Lilith. With cross-screen dragging disabled, check
   that only the base monitor is active. Restore the previous setting.
