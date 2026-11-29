# Spike: priority levels (ticket #15)

Throwaway. Checks that a lower priority level is squeezed only while a higher one is actively downloading, recovers when it stops, keeps a small floor, and that a per-app limit also applies (lower rate wins).

**Run only in the Hyper-V test VM.** TCP download only. Turn QUIC off in Edge first (`edge://flags`, "Experimental QUIC protocol" = Disabled, restart Edge).

## Setup
1. `cd $HOME\floodgate; git pull; git checkout spike/windivert-limiter`
2. Defender may flag the driver again; in an Administrator PowerShell: `Add-MpPreference -ExclusionPath "$HOME\floodgate"`
3. `cd spikes\priority-scheduler; powershell -ExecutionPolicy Bypass -File .\setup.ps1`

## Test A: high squeezes low
1. Administrator PowerShell here: `powershell -ExecutionPolicy Bypass -File .\run.ps1 --app msedge=high --app curl=low`
2. Wait for "driver loaded". In another PowerShell start the low download (copy the real file URL from Edge's Ubuntu download): `curl.exe -L -o NUL <URL>`
3. Wait ~20 s. curl should run at full speed (nothing above it is active).
4. In a new InPrivate Edge window start the Ubuntu download. curl should drop toward ~32 KB/s within about a second.
5. After ~30 s cancel Edge's download. curl should climb back to full speed within about a second.
6. Ctrl+C in the tool, copy the whole output and the `priority-*.csv` from `out\`.

## Test B: priority plus a limit
Repeat with `--app msedge=high --app curl=low:500` (curl is also limited to 500 KB/s). When Edge is idle curl should sit at about 500 KB/s, not full speed; when Edge is active, below 500 (down to the floor).

Report: how many seconds the squeeze and the recovery took, whether curl stayed alive, the estimate column, and the CPU average.
