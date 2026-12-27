# Render Resource Inspector — Research Spike

**Status:** Draft / Research only — Mandatory Pre-Code Review Gate  
**Repository commit:** `595bc1d` (`origin/main`, post-PR #30 Core Simplification)  
**Selected API:** Direct3D 11 (first prototype); cross-API design notes for Direct3D 12 and Vulkan  
**Test application:** `tools/RriSandboxD3D11` (self-authored controlled D3D11 multi-pass sandbox)  
**Author / reviewer:** Cadence engineering (pending user review sign-off)  
**Date:** 2026-12-27  

> **Gate Notice:** This document is a strictly read-only research and architecture gate. No production RRI hook code or runtime render-resource modification may start until this design note is reviewed and approved.

---

## 1. Research question

What rendering-resource metadata, view/descriptor relationships, attachment bindings, and lifetime events can Cadence safely observe in real time through **Direct3D 11** (and how does the same API-neutral model map to **Direct3D 12** and **Vulkan**), versus what semantic roles remain unknown or inferred without explicit engine cooperation?

---

## 2. Test application and authorization

- **Application/project ownership or authorization:** Self-authored, repository-owned minimal Win32/D3D11 executable at `tools/RriSandboxD3D11/`, built only when `-DCADENCE_BUILD_RRI_SANDBOX=ON` and excluded from `Cadence.sln` and release bundles (`dist/Cadence-win-x64`).
- **Graphics API and version:** Direct3D 11 (`ID3D11Device` / `ID3D11DeviceContext`, DXGI 1.2+ flip-model swapchain).
- **GPU/driver/OS:** **Not Yet Validated (pending Windows hardware run)** — target test matrix covers Windows 11 x64 on AMD and NVIDIA discrete GPUs.
- **Window/display mode:** Windowed/borderless flip-model swapchain (`DXGI_SWAP_EFFECT_FLIP_DISCARD`), exercising dynamic resize (`ResizeBuffers`) and immediate + deferred context recording.
- **Why this application is a good controlled test:**
  - Deterministic, known multi-pass pipeline with ground-truth resource roles:
    1. **Offscreen HDR scene color:** `R16G16B16A16_FLOAT` full-res RTV → SRV.
    2. **Scene depth buffer:** `R32_TYPELESS` texture with `D32_FLOAT` DSV and `R32_FLOAT` SRV.
    3. **Half-res velocity-like buffer:** `R16G16_FLOAT` half-res RTV → SRV (deliberately testing non-full-res semantics without guessing from dimensions).
    4. **Temporal history ping-pong pair:** two `R16G16B16A16_FLOAT` textures alternating read (SRV) and write (RTV/UAV) across frames.
    5. **Post-process intermediate:** `R16G16B16A16_FLOAT` UAV → RTV/SRV.
    6. **Swapchain backbuffer:** `R8G8B8A8_UNORM` presented via `IDXGISwapChain::Present`.
  - Deliberately triggers `ResizeBuffers`, resource release/recreation (testing pointer/handle reuse), and a D3D11 deferred context (`CreateDeferredContext` + `ExecuteCommandList`) to verify thread/context safety.
  - Self-authored ownership satisfies **RenderDoc's intended-use restrictions** (debugging user-created applications rather than relying on captures of commercial titles).

---

## 3. API entry points to observe

### 3.1 Primary Prototype — Direct3D 11

| API entry point | Event type | Data captured | Why required | Risk / caveat |
|---|---|---|---|---|
| `ID3D11Device::CreateTexture1D/2D/3D` | `create` | Pointer key, `DXGI_FORMAT`, width/height/depth, mip/array count, sample count, `BindFlags`, `Usage`, `CPUAccessFlags`, `MiscFlags` | Captures ground-truth resource metadata and allocates generational `ResourceId` | Internal overlay/dummy creations must be ignored via `thread_local` guard; late attach misses prior creations |
| `ID3D11Device::CreateRenderTargetView` | `view` | View pointer, parent resource (`GetResource` unref'd immediately), `ViewDimension`, format, mip/slice range | Links RTV bindings back to underlying texture resource | `ID3D11View::GetResource` calls `AddRef`; must release immediately so zero strong refs persist |
| `ID3D11Device::CreateDepthStencilView` | `view` | View pointer, parent resource, `ViewDimension`, format, flags (`READ_ONLY_DEPTH/STENCIL`) | Distinguishes depth-stencil writes/reads and typeless views | Typeless resource (`R32_TYPELESS`) vs. typed view (`D32_FLOAT`) must both be preserved |
| `ID3D11Device::CreateShaderResourceView` | `view` | View pointer, parent resource, `ViewDimension`, format, subresource range | Detects sampled inputs (scene color, depth read, velocity, history) | High call volume during streaming; deduplicate by view pointer + generation |
| `ID3D11Device::CreateUnorderedAccessView` | `view` | View pointer, parent resource, `ViewDimension`, format, mip slice | Detects compute/post-process outputs and history writes | Same immediate-release rule for `GetResource` |
| `ID3D11DeviceContext::OMSetRenderTargets` | `bind` | Context ID, frame index, bound RTV `ResourceId[]`, bound DSV `ResourceId` | Establishes color/depth attachment outputs per pass | Called frequently; record metadata event into fixed ring buffer only |
| `ID3D11DeviceContext::OMSetRenderTargetsAndUnorderedAccessViews` | `bind` | Context ID, RTV `ResourceId[]`, DSV `ResourceId`, UAV `ResourceId[]` | Captures combined graphics + UAV output passes | Preserve exact slot offsets (`UAVStartSlot`) |
| `ID3D11DeviceContext::{VS,PS,CS}SetShaderResources` | `bind` | Context ID, shader stage, start slot, SRV `ResourceId[]` | Links sampled reads to upstream attachments / history | Highest-frequency bind call; gate behind sampling/budgeted aggregation if needed |
| `ID3D11DeviceContext::CSSetUnorderedAccessViews` | `bind` | Context ID, start slot, UAV `ResourceId[]` | Tracks compute-pass writes (e.g., TAA/post-process) | Ignore null/unchanged slot churn where cheap |
| `ID3D11DeviceContext::ExecuteCommandList` | `submit` | Deferred context → immediate context linkage | Associates deferred-context bindings with submission frame | Deferred contexts may be recorded on worker threads concurrently |
| `IDXGISwapChain::GetBuffer` / `Present` / `ResizeBuffers` | `submit` / `resize` | Backbuffer resource tags (`IsSwapchainBackbuffer`), frame boundary, resize invalidation | Separates swapchain outputs from internal RTs and epochs resize events | Hook already exists in `dxgi_hook.cpp`; add metadata callbacks only |
| `SetPrivateDataInterface` (`ComDestructionNotifier`) | `destroy` | Destruction callback for resource/view COM pointer | Zero-per-call-overhead lifetime tracking with zero strong `AddRef`s | Callback must be lock-safe/bounded and never re-enter COM |

### 3.2 Cross-API Design Notes (Not Implemented in M2 PR 1–3)

- **Direct3D 12 (future M2 PR 4+):** Observing `ID3D12CommandQueue::ExecuteCommandLists` alone (currently sampled **1-in-64 calls per thread** in `native/Cadence.Hook/src/dx12_queue_registry.cpp` for presentation-queue association) does **not** expose command-list contents, draw calls, descriptors, or bound attachments. A real D3D12 RRI must track `Create{Committed,Placed,Reserved}Resource`, descriptor heap creation/increments, `Create{RTV,DSV,SRV,UAV}`, `CopyDescriptors`/`CopyDescriptorsSimple` (CPU/GPU descriptor-handle interval maps), command-list reset/close/execute state, `OMSetRenderTargets`, and `ResourceBarrier` (including placed-resource aliasing). Validate offline with **PIX for Windows**.
- **Vulkan (future M2 PR 5+):** Do **not** expand `native/Cadence.Hook/src/vulkan_hook.cpp` with dozens of MinHook ICD detours. Implement Vulkan RRI as an official **Khronos Vulkan Loader Layer** (`VK_LAYER_CADENCE_rri`) observing `vkCreateImage`/`vkDestroyImage`, `vkCreateImageView`/`vkDestroyImageView`, `vkCreateRenderPass`/`vkCreateFramebuffer`, `vkCmdBeginRenderPass`/`vkCmdBeginRendering` (dynamic rendering), `vkCmdPipelineBarrier`/`vkCmdPipelineBarrier2`, descriptor updates, and queue submissions.
- **OpenGL:** Deferred until the D3D11/D3D12/Vulkan graph model is proven.

---

## 4. Resource identity and lifetime model

- **Opaque identity and generation strategy:** Each tracked object receives a 64-bit generational `ResourceId` (`uint32_t slot_index | (uint32_t generation << 32)`). Raw COM pointers are lookup keys *only while alive*; once destroyed, the slot generation increments so a newly allocated object at the same address never inherits stale edges or semantics.
- **Parent-child links:** `GraphicsDevice → ResourceNode → ViewOrDescriptorNode → AttachmentBinding → FrameAssociation`. `ResourceTransition` records state/layout changes (meaningful primarily for D3D12/Vulkan; stubbed cleanly in D3D11).
- **Reference counting and destruction handling (zero strong `AddRef`s):** Reuse the repository's existing `ComDestructionNotifier` pattern (`native/Cadence.Hook/src/dxgi_hook.cpp:106`, attached via `SetPrivateDataInterface`). This prevents holding strong references that would cause `IDXGISwapChain::ResizeBuffers` to fail with `DXGI_ERROR_INVALID_CALL` or leak game VRAM.
- **Handle/pointer reuse handling:** On `destroy` notification, mark the table slot dead and bump `generation`. If a `create` event arrives for an already-live pointer (missed destroy), force-retire the prior slot, increment a `missed_destroy_count` diagnostic counter, and allocate a fresh `ResourceId`.
- **Resize, device reset/removal, and swapchain recreation:** `ResizeBuffers` / `ResizeBuffers1` advances the swapchain epoch and clears cached backbuffer associations. `DXGI_ERROR_DEVICE_REMOVED` / `DXGI_ERROR_DEVICE_RESET` marks the graph state `DeviceLost`, halts new event ingestion, and emits a clean diagnostic status without attempting recovery inside the render hook.
- **Multiple devices, queues, contexts, command lists, and threads:** Every event carries `device_id`, `context_id`, and `thread_id`. Immediate and deferred contexts are tracked independently until `ExecuteCommandList` stitches their frame association.
- **Late-attach honesty:** If RRI enables after swapchain/device creation, set `IncompleteCapture = true` in the exported metadata so downstream consumers know pre-existing resources may be missing creation descriptors until queried or recreated.

---

## 5. What can be known vs inferred

| Candidate semantic | Direct API evidence | Additional capture evidence | Confidence | Remaining unknowns |
|---|---|---|---|---|
| **Swapchain output** | Returned by `IDXGISwapChain::GetBuffer` and presented at `Present` | Matches swapchain backbuffer list in RenderDoc | `High` | Multi-swapchain/overlay composition intent |
| **Scene color** | Full-res HDR/linear color RTV bound with depth attachment, later sampled as SRV/UAV | RenderDoc draw sequence and visual texture viewer confirm main geometry output | `Medium` | Whether multiple HDR buffers represent pre-tonemap, transparency, or reflection probes |
| **Depth** | Bound as DSV (`D32_FLOAT` / `D24_UNORM_S8_UINT` / typeless view), optionally sampled later as SRV | RenderDoc geometry-pass DSV timeline confirms main depth | `High` (role) / `Medium` (primary vs. shadow/UI) | Shadow maps, planar reflections, or secondary depth pre-passes without draw/camera context |
| **Motion vectors / velocity** | 2-channel float/SNORM RTV/UAV written before temporal pass and sampled alongside depth/color | RenderDoc texture viewer and shader I/O confirm screen-space velocity encoding | `Low` (API only) / `Unknown` without capture or adapter | Encoding scale, jitter convention, sign/Y-flip, and whether zero-motion vs. packed masks |
| **Temporal history** | Ping-pong SRV/RTV/UAV pair where frame N writes resource A and frame N+1 reads A while writing B | Cross-frame capture confirms accumulation buffer | `Low`–`Medium` | Could be exposure history, SSAO/volumetric reprojection, or GI history rather than TAA color |
| **Post-process target** | Bound after primary HDR/depth pass, reads prior color SRV, feeds swapchain blit/copy | RenderDoc pass ordering and shader inspection | `Medium` | Exact effect (bloom, DOF, tone mapping, HUD composite, external upscaler) |

> **Rule:** Never label any resource based on dimensions or `DXGI_FORMAT` alone. Every candidate in the exported inventory carries `confidence`, `evidence[]`, `unknowns[]`, and API support status; `Unknown` is always an acceptable outcome.

---

## 6. Validation with a trusted capture

- **Tool and version:** **RenderDoc** (offline validation only; never a runtime dependency of Cadence). Future D3D12 validation will use **PIX for Windows**.
- **Capture procedure:**
  1. Launch self-authored `tools/RriSandboxD3D11.exe` with RRI disabled → record baseline CPU/GPU frame times and capture 2 consecutive frames in RenderDoc.
  2. Launch with RRI enabled (metadata-only mode) → export out-of-band JSON inventory for 2 consecutive frames and capture the same scene in RenderDoc.
  3. Trigger a window resize and repeat capture/export.
- **Object inventory comparison:** Verify every live `ID3D11Texture2D` and view created by `RriSandboxD3D11` appears with matching dimensions, format, sample count, `BindFlags`, and swapchain flag.
- **Attachment/binding comparison:** Verify `OMSetRenderTargets*` and SRV/UAV binding edges match RenderDoc's pass timeline across all 6 sandbox passes (including deferred-context pass).
- **Event timeline comparison:** Confirm ping-pong history alternation (frame N → A, frame N+1 → B) and clean teardown/epoch bump on `ResizeBuffers`.
- **Known differences between offline capture and runtime RRI:** RenderDoc sees full draw calls, shader bytecode, constants, and replay pixel history. Runtime metadata-only RRI deliberately avoids shader decompilation, draw-by-draw state mirrors, and GPU readbacks to stay inside the overhead budget.
- **Tool-use authorization / restrictions checked:** Strictly scoped to self-authored `tools/RriSandboxD3D11`. Commercial games are excluded from RenderDoc capture validation.

---

## 7. Instrumentation overhead

| Test | CPU frame-time delta | GPU frame-time delta | Hitch / 1% low impact | Notes |
|---|---:|---:|---:|---|
| Instrumentation disabled | baseline | baseline | baseline | Target baseline on `RriSandboxD3D11` |
| RRI enabled, metadata only | **Target Budget: `< 0.15 ms`** *(Pending Hardware Measurement)* | **Target Budget: `0.00 ms`** *(Pending Hardware Measurement)* | **Target Budget: `0` added hitches** *(Pending Hardware Measurement)* | No GPU passes, no readbacks, no hot-path heap allocations |

### Bounded Design Parameters
- **Pre-allocated memory ceiling:** `≤ 4 MB` fixed-size pools (resource table, view table, edge list, and event ring buffer). Zero `new`/`malloc` on render/API hot paths.
- **Buffering & aggregation:** Lock-free/per-thread fixed ring buffer written on API threads and drained by a single low-priority background aggregator thread.
- **Backpressure:** If a ring buffer fills, drop the newest metadata event and increment `dropped_event_count` — **never** block or spin on the game's render thread.
- **Feature-off path:** Single relaxed atomic check gated by opt-in `FlagEnableResourceInspector = 1u << 9`. When disabled, RRI performs zero tracking and emits no events.

---

## 8. Safety and failure behavior

- **Reentrancy protection:** `native/Cadence.Hook/src/dxgi_hook.cpp:90` currently uses a global `std::atomic<bool> g_in_internal_create`. RRI must use a **`thread_local` internal-scope guard** around overlay rendering, dummy-device creation, flip-save calls, and `ID3D11View::GetResource` probes so unrelated game threads are never accidentally skipped or double-counted.
- **Locking/concurrency strategy:** Avoid holding global mutexes across original D3D11 calls. Use fixed lock-free event producers; confine graph mutation and JSON serialization to the background aggregator thread.
- **Bounded work on API hot paths:** O(1) slot lookup/insert + fixed-size POD event enqueue only.
- **No GPU readbacks / no extra passes confirmed:** Strictly metadata/pointer/enum reads; zero `Map`, `CopyResource`, `CopySubresourceRegion`, timestamp injections, or draw calls.
- **Device removal / invalid object handling:** Catch `DXGI_ERROR_DEVICE_REMOVED` / `DEVICE_RESET` and null pointers gracefully; transition graph state to `DeviceLost` and stop emitting events.
- **Out-of-band export (IPC safety):** The shared-memory `IpcBlock` / `NativeIpcBlock` is a packed **256-byte** struct with only **40 reserved bytes** (offset `216..255`). RRI graphs must **never** be packed into `IpcBlock`; export summarized JSON inventories out-of-band on demand only.
- **RRI disable / rollback behavior:** Clearing `FlagEnableResourceInspector` immediately stops event ingestion and allows background pool drain/reset cleanly without unloading the hook DLL or disturbing frame pacing.

---

## 9. Proposed implementation

### M2 PR 2 — Platform-independent core + controlled sandbox (Linux CTest-verifiable)
- `native/Cadence.Hook/include/cadence/rri_model.h` — API-neutral POD event & node structs, generational `ResourceId`, candidate/confidence enums.
- `native/Cadence.Hook/include/cadence/rri_ring_buffer.h` — Fixed-capacity lock-free SPSC ring buffer with drop counter.
- `native/Cadence.Hook/include/cadence/rri_graph.h` & `src/rri_graph.cpp` — Fixed-pool graph builder handling create/view/bind/destroy/resize/late-attach/missed-destroy.
- `native/Cadence.Hook/include/cadence/rri_classifier.h` & `src/rri_classifier.cpp` — Conservative evidence-based semantic candidate scorer (never classifies from dimensions/format alone) + JSON serializer.
- `native/tests/rri_graph_tests.cpp` — Deterministic C++20 CTest target verifying generational reuse, resize epochs, late-attach flag, overflow drop behavior, and candidate confidence rules.
- `tools/RriSandboxD3D11/` — Controlled D3D11 multi-pass sandbox behind CMake option `-DCADENCE_BUILD_RRI_SANDBOX=ON` (Windows-only target, excluded from `Cadence.sln` and release bundles).

### M2 PR 3 — Opt-in read-only D3D11 hook (Windows hardware + RenderDoc validation)
- `native/Cadence.Hook/src/d3d11_rri_hook.h` & `d3d11_rri_hook.cpp` — Opt-in MinHook detours for Section 3.1, `thread_local` internal guard, `ComDestructionNotifier` lifetime tracking, background aggregator thread, on-demand JSON export.
- `native/Cadence.Hook/include/cadence/ipc_protocol.h` & `src/Cadence/Services/NativeIpcProtocol.cs` — Additive opt-in flag `FlagEnableResourceInspector = 1u << 9` only (preserving exact **256-byte** packed struct size and offsets).

### Build / CI & Migration Impact
- `cadence_pacer` CMake library adds pure C++20 `rri_*` files compiled on both Linux (GCC) and Windows (MSVC) CTest pipelines.
- `tools/RriSandboxD3D11` is gated off by default (`OFF`) so default release packaging is unaffected.
- Zero breaking changes to `config.json`, `GameProfile`, or `recovery.json` (new flag defaults to `false`).

---

## 10. Explicit non-goals

This spike and the M2 RRI prototype explicitly do **not**:
- Resize, recreate, or replace any game texture, depth buffer, or render target.
- Modify descriptors, views, barriers, viewports, render passes, or command lists.
- Inject shaders, post-processing passes, or synthetic motion blur.
- Perform GPU readbacks, synchronous `Map`/`Copy` stalls, or frame dumps.
- Scan or write game process memory to locate engine internals.
- Attempt generic/universal Dynamic Resolution Scaling (DRS).

**Intervention gate:** Any runtime visual/resolution intervention belongs exclusively to **M3–M4** (capability-driven, game-native integrations with transactional rollback), never to RRI.

---

## 11. Recommendation and go/no-go

**Recommendation:** **GO (Conditional on Review Sign-Off)**

**Reason:** Building the pure C++20 `cadence::rri` graph/classifier core + deterministic CTest suite + self-authored `tools/RriSandboxD3D11` first cleanly separates testable graph/lifetime correctness from Windows hook risk, preserves all existing Cadence frame-pacing behavior, respects RenderDoc's self-authored-app restrictions, and establishes an explicit overhead budget before any D3D11 detour is enabled.

**Conditions before implementation:**
1. User review sign-off on this spike doc (especially Section 3.1 D3D11 scope, Section 7 target budgets, and Section 10 non-goals).
2. Confirm PR #31 (Stability Guard 2.0 M1 PR 1–2) CI passes on `windows-latest` and `linux-native-pacer-tests`.
3. Do not begin M2 PR 3 (`d3d11_rri_hook`) until M2 PR 2 passes Linux/Windows CTest and `RriSandboxD3D11` compiles cleanly on Windows CI.

**Next PR scope:** **M2 PR 2** — pure platform-independent C++20 `cadence::rri` core (`rri_{model,ring_buffer,graph,classifier}`), `native/tests/rri_graph_tests.cpp`, and optional `tools/RriSandboxD3D11/` scaffold (zero changes to `dxgi_hook.cpp`, `ipc_protocol.h`, or the WPF app).
