# Pulse

[Download Pulse.exe for Windows](https://github.com/LuvMeltyy/Pulse/releases/latest/download/Pulse.exe)

Save the executable in a folder you can write to and launch it. Pulse displays CPU, RAM, network and storage activity. GPU utilization, temperature and VRAM use require an NVIDIA driver with nvidia-smi.

Press **Ctrl + Alt + O** to toggle the top-left overlay. Click **Change key** and press a new shortcut to rebind it. Escape cancels. Keep Pulse running while using the overlay. Settings live in `%LOCALAPPDATA%\LuvMeltyy\Pulse`.

## Updates

Pulse checks GitHub Releases at startup and every six hours. It verifies the size and SHA-256 digest of newer releases, then installs the downloaded build when you exit. Open Pulse again to use the new version.

## Publishing

Push changes to `Pulse.cs` on `main` to build and publish a new Windows executable automatically. The GitHub Actions workflow assigns version 1.0 followed by the run number. Keep the assembly version placeholder in the source so the workflow can replace it.
