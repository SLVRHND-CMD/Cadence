# Third-Party Notices & Attribution

**Cadence** *(formerly ConsoleMode Pro)* is licensed under the MIT License.

---

## Community FSR 4 & Upscaler Ecosystem (Supported, Not Bundled)

In **Milestone 3A**, **Cadence** includes an optional **FSR 4 & Upscaler Boost** file manager that helps users safely deploy, back up (`.cmpro.orig`), and one-click restore **user-supplied** upscaler files inside single-player game directories—especially helpful for AMD RDNA 2 GPUs such as the **Radeon RX 6600**.

Because the upstream projects below use copyleft or vendor-shader licenses that cannot be relicensed under MIT, **Cadence never bundles or redistributes their binaries**. Users can either use the in-app one-click downloader (which fetches directly from upstream GitHub releases with SHA-256 verification) or point Cadence to their own local folders:

- **OptiScaler** (`https://github.com/optiscaler/OptiScaler`) & **OptiScaler-BC250** (`https://github.com/tuncer-scout24/OptiScaler-BC250`)  
  Licensed under **GNU GPL-3.0**. Provides the universal `dxgi.dll` upscaler bridge so FSR 3.1 / XeSS / DLSS inputs can route to FSR 4.

- **FSR 4 Shader Performance Overrides** (`https://github.com/zgauthier2000/fsr4-shader-performance-overrides`)  
  Licensed under **GNU GPL-2.0+** (modified AMD FidelityFX shaders). Provides optimized `r2` (`exact` / `lossy`) and `4.1.2l` (`exact` / `lossy`) `amd_fidelityfx_upscaler_dx12.dll` shader overrides for RDNA 2 / RX 6000 GPUs (alongside read-only Windows `System32\amdxcffx64.dll` driver detection).

- **Rayekkk/FSR4Injector** (`https://github.com/Rayekkk/FSR4Injector`)  
  Inspiration for safe per-game FSR 4 DLL deployment, clean variant organization, and safe game-folder rollback patterns.

---

## Bundled Native Dependencies

The compiled native libraries (`ConsoleModePro.Hook.x64.dll` and `ConsoleModePro.Drivers.x64.dll`) statically incorporate the following open-source and vendor SDK components:

### 1. Dear ImGui (`https://github.com/ocornut/imgui`) — MIT License
Copyright (c) 2014-2025 Omar Cornut

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

---

### 2. MinHook (`https://github.com/TsudaKageyu/minhook`) — BSD 2-Clause License
Copyright (C) 2009-2017 Tsuda Kageyu. All rights reserved.

Redistribution and use in source and binary forms, with or without modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following disclaimer in the documentation and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

---

### 3. NVIDIA NVAPI (`https://github.com/NVIDIA/nvapi`) — MIT License
Copyright (c) 2019-2024 NVIDIA CORPORATION & AFFILIATES. All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

---

### 4. AMD ADLX (`https://github.com/GPUOpen-LibrariesAndSDKs/ADLX`) — MIT License
Copyright (c) 2021-2025 Advanced Micro Devices, Inc. All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

---

### 5. Khronos Vulkan-Headers (`https://github.com/KhronosGroup/Vulkan-Headers`) — Apache-2.0 OR MIT License
Copyright (c) 2015-2024 The Khronos Group Inc.

Used under the MIT / Apache-2.0 dual license for Vulkan C header definitions (`vulkan.h` / `vk_platform.h`) compiled into `ConsoleModePro.Hook.x64.dll`.
