namespace Zoom
{
    using GameHelper;
    using GameHelper.Plugin;
    using ImGuiNET;
    using Newtonsoft.Json;
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Runtime.InteropServices;

    /// <summary>
    ///     GameHelper port of the WheresMyZoomAt zoom patch (credits: doubleespressobro).
    ///     Raises the camera zoom-out limit (configurable) and can disable mouse-wheel zoom.
    /// </summary>
    public sealed class Zoom : PCore<ZoomSettings>
    {
        private string SettingPathname => Path.Join(this.DllDirectory, "config", "settings.txt");

        /// <summary>
        ///     Re-checks patch integrity roughly once per second (60 render frames).
        /// </summary>
        private const int VerifyIntervalFrames = 60;

        /// <summary>
        ///     Zoom clamp instruction: minss xmm1, cs:&lt;maxZoom&gt; ; movss [rsi+450h], xmm1 ; mov byte [r14+6], 1
        /// </summary>
        private const string ZoomClampPattern = "F3 0F 5D 0D ? ? ? ? F3 0F 11 8E ? ? ? ? 41 C6 06 01";

        /// <summary>
        ///     Wheel-zoom step: mulss xmm1, cs:&lt;step&gt; ; addss xmm1, [&lt;reg&gt;+&lt;zoom&gt;] ; maxss xmm1, xmm0.
        ///     Exact encodings first, loose fallback last (in case a game update changes registers).
        /// </summary>
        private static readonly string[] WheelZoomPatterns =
        {
            "F3 0F 59 0D ? ? ? ? F3 0F 58 8F ? ? ? ? F3 0F 5F",
            "F3 0F 59 0D ? ? ? ? F3 0F 58 8B ? ? ? ? F3 0F 5F",
            "F3 0F 59 0D ? ? ? ? F3 0F 58 ? ? ? ? ? F3 0F 5F",
        };

        public override void OnEnable(bool isGameOpened)
        {
            if (File.Exists(this.SettingPathname))
            {
                try
                {
                    var content = File.ReadAllText(this.SettingPathname);
                    var serializerSettings = new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace };
                    this.Settings = JsonConvert.DeserializeObject<ZoomSettings>(content, serializerSettings) ?? new ZoomSettings();
                }
                catch (Exception ex)
                {
                    this.Logger.Error("Failed to load settings, using defaults.", ex);
                    this.Settings = new ZoomSettings();
                }
            }

            this.appliedZoomValue = float.NaN;
        }

        public override void OnDisable()
        {
            // Restore original game instructions so a later re-enable can patch cleanly.
            if (this.zoomPatchApplied && this.processHandle != 0 && this.zoomOriginalBytes.Length == 8)
            {
                WriteProcessMemory(this.processHandle, this.zoomClampAddress, this.zoomOriginalBytes, 8, out _);
            }

            this.RestoreWheelZoomPatch();

            if (this.processHandle != 0)
            {
                CloseHandle(this.processHandle);
                this.processHandle = 0;
            }

            this.ResetPatchState();
        }

        public override void SaveSettings()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(this.SettingPathname)!);
            var settingsData = JsonConvert.SerializeObject(this.Settings, Formatting.Indented);
            File.WriteAllText(this.SettingPathname, settingsData);
        }

        public override void DrawSettings()
        {
            float zoomValue = this.Settings.ZoomValue;
            if (ImGui.DragFloat(
                    this.PluginText.Label("zoom.value", "Zoom value", "ZoomValue"),
                    ref zoomValue,
                    0.1f,
                    5.0f,
                    100.0f,
                    "%.1f"))
            {
                this.Settings.ZoomValue = zoomValue;
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(this.PluginText.T(
                    "zoom.value.tooltip",
                    "Maximum camera zoom-out distance. Higher values zoom the camera out further."));
            }

            bool disableWheelZoom = this.Settings.DisableMouseWheelZoom;
            if (ImGui.Checkbox(
                    this.PluginText.Label("zoom.disableWheel", "Disable mouse wheel zoom", "DisableWheelZoom"),
                    ref disableWheelZoom))
            {
                this.Settings.DisableMouseWheelZoom = disableWheelZoom;
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(this.PluginText.T(
                    "zoom.disableWheel.tooltip",
                    "When checked, scrolling the mouse wheel no longer zooms the camera."));
            }
        }

        public override void DrawUI()
        {
            if (this.baseAddress == IntPtr.Zero && Core.Process.Pid != 0)
            {
                InitializeProcess();
                ApplyZoomPatch();
                if (this.Settings.DisableMouseWheelZoom)
                {
                    ApplyWheelZoomPatch();
                }
            }

            if (!this.zoomPatchApplied)
            {
                return;
            }

            this.frameCounter++;
            bool valueChanged = float.IsNaN(this.appliedZoomValue) || this.appliedZoomValue != this.Settings.ZoomValue;

            // Keep the clamp value in sync with the settings UI (live edits), and
            // periodically re-assert the patch in case the game overwrote it.
            if (valueChanged || this.frameCounter % VerifyIntervalFrames == 0)
            {
                if (valueChanged && WriteValueToMemory(this.zoomMemoryAllocation, this.Settings.ZoomValue))
                {
                    this.appliedZoomValue = this.Settings.ZoomValue;
                }

                if (!VerifyZoomPatchIntact() && WriteZoomPatch())
                {
                    this.Logger.Info("Zoom patch re-applied (the game had overwritten it).");
                }
            }

            // Apply or remove the wheel-zoom patch as the checkbox changes.
            if (this.Settings.DisableMouseWheelZoom)
            {
                ApplyWheelZoomPatch();
            }
            else if (this.wheelPatchApplied)
            {
                RestoreWheelZoomPatch();
            }
        }

        private void ResetPatchState()
        {
            this.process = null;
            this.SigScan = null;
            this.baseAddress = IntPtr.Zero;
            this.zoomMemoryAllocation = IntPtr.Zero;
            this.zoomClampAddress = IntPtr.Zero;
            this.zoomOriginalBytes = Array.Empty<byte>();
            this.expectedZoomStub = Array.Empty<byte>();
            this.zoomPatchApplied = false;
            this.appliedZoomValue = float.NaN;
            this.wheelMemoryAllocation = IntPtr.Zero;
            this.wheelZoomAddress = IntPtr.Zero;
            this.wheelOriginalBytes = Array.Empty<byte>();
            this.wheelPatchApplied = false;
            this.wheelPatchUnavailable = false;
            this.frameCounter = 0;
        }

        private void InitializeProcess()
        {
            try
            {
                this.process = Process.GetProcessById((int)Core.Process.Pid);
                this.baseAddress = this.process.Modules[0].BaseAddress;
                this.processHandle = OpenProcess(0x1F0FFF, false, this.process.Id);

                this.SigScan = new SigScanSharp(this.processHandle);
                this.SigScan.SelectModule(this.process.Modules[0]);
            }
            catch (Exception ex)
            {
                this.Logger.Error("Failed to initialize the game process.", ex);
                this.baseAddress = IntPtr.Zero;
            }
        }

        /// <summary>
        ///     Allocates memory for patch code. Prefers a dedicated allocation: zero-filled
        ///     padding inside the game image can be reused by the game later, which used to
        ///     silently break the patch ("zoom no longer locks after zooming out").
        /// </summary>
        private IntPtr AllocatePatchRegion()
        {
            if (this.processHandle != 0 && this.baseAddress != IntPtr.Zero)
            {
                foreach (IntPtr hint in new[]
                {
                    IntPtr.Add(this.baseAddress, 0x20000000),
                    IntPtr.Subtract(this.baseAddress, 0x20000000),
                    IntPtr.Zero,
                })
                {
                    IntPtr region = VirtualAllocEx(this.processHandle, hint, 0x1000, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                    if (region == IntPtr.Zero)
                    {
                        continue;
                    }

                    // The detour jumps are rel32; keep the region within +/-2GB of the module.
                    if (Math.Abs(region.ToInt64() - this.baseAddress.ToInt64()) < 0x7FF00000)
                    {
                        return region;
                    }

                    VirtualFreeEx(this.processHandle, region, UIntPtr.Zero, MEM_RELEASE);
                }
            }

            // Fallback: legacy behaviour - reuse unused zero padding near the module.
            return FindUnusedSection(this.baseAddress - 0x10000, 1000, 10);
        }

        IntPtr FindNextFreeMemoryRegion(IntPtr startAddress, uint size)
        {
            MEMORY_BASIC_INFORMATION mbi;
            IntPtr address = startAddress - 0x10000;

            while (VirtualQueryEx(this.processHandle, address, out mbi, (uint)Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION))) != IntPtr.Zero)
            {
                if (mbi.State == MEM_FREE && mbi.RegionSize.ToInt64() >= size)
                {
                    return mbi.BaseAddress;
                }

                address = IntPtr.Add(mbi.BaseAddress, (int)mbi.RegionSize);
            }

            return IntPtr.Zero;
        }

        IntPtr FindUnusedSection(IntPtr startAddress, int maxBytesToCheck, int count)
        {
            const int bufferSize = 4096;
            byte[] buffer = new byte[bufferSize];
            IntPtr address = startAddress;
            int bytesRead;

            while (maxBytesToCheck > 0)
            {
                int bytesToRead = Math.Min(bufferSize, maxBytesToCheck);

                if (!ReadProcessMemory(this.processHandle, address, buffer, (uint)bytesToRead, out bytesRead))
                {
                    break;
                }

                int zeroCount = 0;

                for (int i = 0; i < bytesRead; i++)
                {
                    if (buffer[i] == 0x00)
                    {
                        zeroCount++;
                        if (zeroCount == count)
                        {
                            return IntPtr.Add(address, i - count + 1);
                        }
                    }
                    else
                    {
                        zeroCount = 0;
                    }
                }

                address = IntPtr.Add(address, bytesRead);
                maxBytesToCheck -= bytesRead;
            }

            return IntPtr.Zero;
        }

        private bool WriteValueToMemory(IntPtr address, float value)
        {
            byte[] valueBytes = BitConverter.GetBytes(value);
            return WriteProcessMemory(this.processHandle, address, valueBytes, (uint)valueBytes.Length, out _);
        }

        private bool WriteJumpToMemory(IntPtr originalAddress, long jumpOffset, int nopSize, bool useCustomNOP)
        {
            Span<byte> jumpInstruction = stackalloc byte[5];
            jumpInstruction[0] = 0xE9;
            BitConverter.TryWriteBytes(jumpInstruction.Slice(1, 4), (int)jumpOffset);

            Span<byte> nopInstruction = stackalloc byte[nopSize];
            if (useCustomNOP)
            {
                if (nopSize == 4)
                {
                    nopInstruction[0] = 0x0F;
                    nopInstruction[1] = 0x1F;
                    nopInstruction[2] = 0x40;
                    nopInstruction[3] = 0x00;
                }
                else if (nopSize == 3)
                {
                    nopInstruction[0] = 0x0F;
                    nopInstruction[1] = 0x1F;
                    nopInstruction[2] = 0x00;
                }
            }
            else
            {
                for (int i = 0; i < nopSize; i++)
                {
                    nopInstruction[i] = 0x90;
                }
            }

            if (!WriteProcessMemory(this.processHandle, originalAddress, jumpInstruction.ToArray(), (uint)jumpInstruction.Length, out _))
            {
                return false;
            }

            if (!WriteProcessMemory(this.processHandle, IntPtr.Add(originalAddress, jumpInstruction.Length), nopInstruction.ToArray(), (uint)nopInstruction.Length, out _))
            {
                return false;
            }

            return true;
        }

        private bool WriteMinssInstruction(IntPtr baseAddress, IntPtr patchAddress, IntPtr origAddress)
        {
            long relativeValueAddr = baseAddress.ToInt64() - IntPtr.Add(patchAddress, 8).ToInt64();
            long relativeJumpBackAddr = origAddress.ToInt64() + 3 - IntPtr.Add(patchAddress, 8).ToInt64();

            Span<byte> newCode = stackalloc byte[14];
            newCode[0] = 0xF3;
            newCode[1] = 0x0F;
            newCode[2] = 0x5D;
            newCode[3] = 0x0D;

            BitConverter.TryWriteBytes(newCode.Slice(4, 4), (int)relativeValueAddr);

            newCode[8] = 0xE9;
            BitConverter.TryWriteBytes(newCode.Slice(9, 4), (int)relativeJumpBackAddr);

            newCode[13] = 0xC3;

            return WriteProcessMemory(this.processHandle, patchAddress, newCode.ToArray(), (uint)newCode.Length, out _);
        }

        /// <summary>
        ///     Patches the zoom clamp so the camera can zoom out to Settings.ZoomValue.
        /// </summary>
        private void ApplyZoomPatch()
        {
            if (this.zoomPatchApplied || this.SigScan == null)
            {
                return;
            }

            IntPtr clampAddress = (IntPtr)this.SigScan.FindPattern(ZoomClampPattern, out _);
            if (clampAddress == IntPtr.Zero)
            {
                this.Logger.Error("Zoom clamp instruction not found - the game version may have changed.");
                return;
            }

            IntPtr region = AllocatePatchRegion();
            if (region == IntPtr.Zero)
            {
                this.Logger.Error("Failed to allocate memory for the zoom patch.");
                return;
            }

            this.zoomMemoryAllocation = region;
            this.zoomClampAddress = clampAddress;

            if (this.zoomOriginalBytes.Length != 8)
            {
                this.zoomOriginalBytes = new byte[8];
                ReadProcessMemory(this.processHandle, clampAddress, this.zoomOriginalBytes, 8, out _);
            }

            if (!WriteZoomPatch())
            {
                this.Logger.Error("Failed to write the zoom patch.");
                this.zoomMemoryAllocation = IntPtr.Zero;
                this.zoomClampAddress = IntPtr.Zero;
                return;
            }

            this.zoomPatchApplied = true;
            this.Logger.Info($"Zoom clamp patch applied (zoom value {this.Settings.ZoomValue}).");
        }

        /// <summary>
        ///     Writes the clamp value + detour (jump into a minss stub that loads our value,
        ///     then jumps back). Safe to call repeatedly.
        /// </summary>
        private bool WriteZoomPatch()
        {
            IntPtr stubAddress = IntPtr.Add(this.zoomMemoryAllocation, sizeof(float) + 2);

            if (!WriteValueToMemory(this.zoomMemoryAllocation, this.Settings.ZoomValue))
            {
                return false;
            }

            long relativeAddress = stubAddress.ToInt64() - IntPtr.Add(this.zoomClampAddress, 5).ToInt64();
            if (!WriteJumpToMemory(this.zoomClampAddress, relativeAddress, 3, false))
            {
                return false;
            }

            if (!WriteMinssInstruction(this.zoomMemoryAllocation, stubAddress, this.zoomClampAddress))
            {
                return false;
            }

            this.appliedZoomValue = this.Settings.ZoomValue;
            this.expectedZoomStub = BuildExpectedZoomStub(stubAddress);
            return true;
        }

        /// <summary>
        ///     Mirrors WriteMinssInstruction so the integrity check can compare bytes.
        /// </summary>
        private byte[] BuildExpectedZoomStub(IntPtr stubAddress)
        {
            byte[] code = new byte[14];
            code[0] = 0xF3;
            code[1] = 0x0F;
            code[2] = 0x5D;
            code[3] = 0x0D;
            BitConverter.TryWriteBytes(code.AsSpan(4, 4), (int)(this.zoomMemoryAllocation.ToInt64() - IntPtr.Add(stubAddress, 8).ToInt64()));
            code[8] = 0xE9;
            BitConverter.TryWriteBytes(code.AsSpan(9, 4), (int)(this.zoomClampAddress.ToInt64() + 3 - IntPtr.Add(stubAddress, 8).ToInt64()));
            code[13] = 0xC3;
            return code;
        }

        /// <summary>
        ///     Verifies the clamp value, the stub and the game-side detour are still intact.
        /// </summary>
        private bool VerifyZoomPatchIntact()
        {
            if (this.expectedZoomStub.Length != 14 || this.zoomMemoryAllocation == IntPtr.Zero)
            {
                return false;
            }

            IntPtr stubAddress = IntPtr.Add(this.zoomMemoryAllocation, sizeof(float) + 2);
            byte[] valueBytes = new byte[4];
            byte[] stubBytes = new byte[14];
            byte[] clampBytes = new byte[8];

            return ReadProcessMemory(this.processHandle, this.zoomMemoryAllocation, valueBytes, 4, out _)
                && ReadProcessMemory(this.processHandle, stubAddress, stubBytes, 14, out _)
                && ReadProcessMemory(this.processHandle, this.zoomClampAddress, clampBytes, 8, out _)
                && valueBytes.SequenceEqual(BitConverter.GetBytes(this.appliedZoomValue))
                && stubBytes.SequenceEqual(this.expectedZoomStub)
                && clampBytes[0] == 0xE9
                && clampBytes[5] == 0x90
                && clampBytes[6] == 0x90
                && clampBytes[7] == 0x90;
        }

        /// <summary>
        ///     Disables mouse-wheel zoom by zeroing the wheel delta: the per-notch zoom step
        ///     (mulss xmm1, &lt;step&gt;) is detoured into a stub that clears xmm1 before the
        ///     original addss/maxss run, so scrolling no longer changes the zoom.
        /// </summary>
        private void ApplyWheelZoomPatch()
        {
            if (this.wheelPatchApplied || this.wheelPatchUnavailable || this.SigScan == null)
            {
                return;
            }

            IntPtr mulssAddress = IntPtr.Zero;
            string matchedPattern = null;
            foreach (string pattern in WheelZoomPatterns)
            {
                mulssAddress = (IntPtr)this.SigScan.FindPattern(pattern, out _);
                if (mulssAddress != IntPtr.Zero)
                {
                    matchedPattern = pattern;
                    break;
                }
            }

            if (mulssAddress == IntPtr.Zero)
            {
                this.wheelPatchUnavailable = true;
                this.Logger.Error("Wheel-zoom instruction not found - the game version may have changed; the disable-wheel-zoom option will not work.");
                return;
            }

            IntPtr region = AllocatePatchRegion();
            if (region == IntPtr.Zero)
            {
                this.Logger.Error("Failed to allocate memory for the wheel zoom patch.");
                return;
            }

            if (this.wheelOriginalBytes.Length != 8)
            {
                this.wheelOriginalBytes = new byte[8];
                if (!ReadProcessMemory(this.processHandle, mulssAddress, this.wheelOriginalBytes, 8, out _))
                {
                    this.Logger.Error("Failed to read the original wheel-zoom instruction.");
                    return;
                }
            }

            // Stub: xorps xmm1, xmm1 (clear the wheel delta); jmp back after the mulss.
            Span<byte> stub = stackalloc byte[8];
            stub[0] = 0x0F;
            stub[1] = 0x57;
            stub[2] = 0xC9;
            stub[3] = 0xE9;
            BitConverter.TryWriteBytes(stub.Slice(4, 4), (int)(mulssAddress.ToInt64() - region.ToInt64()));

            if (!WriteProcessMemory(this.processHandle, region, stub.ToArray(), (uint)stub.Length, out _))
            {
                this.Logger.Error("Failed to write the wheel-zoom stub.");
                return;
            }

            long relativeAddress = region.ToInt64() - (mulssAddress.ToInt64() + 5);
            if (!WriteJumpToMemory(mulssAddress, relativeAddress, 3, false))
            {
                this.Logger.Error("Failed to write the wheel-zoom jump.");
                return;
            }

            this.wheelMemoryAllocation = region;
            this.wheelZoomAddress = mulssAddress;
            this.wheelPatchApplied = true;
            this.Logger.Info($"Wheel zoom disabled (patched '{matchedPattern}' at 0x{mulssAddress.ToInt64():X}).");
        }

        private void RestoreWheelZoomPatch()
        {
            if (!this.wheelPatchApplied || this.processHandle == 0 || this.wheelOriginalBytes.Length != 8)
            {
                this.wheelPatchApplied = false;
                return;
            }

            WriteProcessMemory(this.processHandle, this.wheelZoomAddress, this.wheelOriginalBytes, (uint)this.wheelOriginalBytes.Length, out _);
            this.wheelPatchApplied = false;
        }

        const uint MEM_COMMIT = 0x1000;
        const uint MEM_RESERVE = 0x2000;
        const uint MEM_FREE = 0x00010000;
        const uint MEM_RELEASE = 0x00008000;
        const uint PAGE_EXECUTE_READWRITE = 0x40;

        [DllImport("kernel32.dll")]
        public static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, int processId);

        [DllImport("kernel32.dll")]
        public static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, uint dwSize, out int lpNumberOfBytesRead);

        [DllImport("kernel32.dll")]
        public static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, uint size, out int lpNumberOfBytesWritten);

        [DllImport("kernel32.dll")]
        public static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, uint dwSize, uint flAllocationType, uint flProtect);

        [DllImport("kernel32.dll")]
        private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

        [DllImport("kernel32.dll")]
        public static extern IntPtr VirtualQueryEx(IntPtr hProcess, IntPtr lpAddress, out MEMORY_BASIC_INFORMATION lpBuffer, uint dwLength);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORY_BASIC_INFORMATION
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public IntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }

        IntPtr baseAddress = IntPtr.Zero;
        nint processHandle = 0;
        SigScanSharp SigScan;
        Process process;

        IntPtr zoomMemoryAllocation;
        IntPtr zoomClampAddress;
        byte[] zoomOriginalBytes = Array.Empty<byte>();
        byte[] expectedZoomStub = Array.Empty<byte>();
        bool zoomPatchApplied;
        float appliedZoomValue = float.NaN;

        IntPtr wheelMemoryAllocation;
        IntPtr wheelZoomAddress;
        byte[] wheelOriginalBytes = Array.Empty<byte>();
        bool wheelPatchApplied;
        bool wheelPatchUnavailable;

        int frameCounter;
    }
}