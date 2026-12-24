# AGENTS.md

Agent entry point for the **ATCP** repository. This file is a map, not a manual —
it tells you where things live and what to read before you touch them. Follow the
links for detail; do not duplicate their content here.

## What ATCP Is

ATCP (Audio Transmission Control Protocol) is a **pure C99, zero-dependency**
protocol-stack library that carries a bidirectional data link over a 3.5 mm audio
cable (Speaker Out ↔ Mic In) between a PC host and an MCU device. The stack is
organized in five layers (Physical → Modulation → Coding → Link → API). A C#
simulator emulates the audio channel with in-memory FIFOs for hardware-free testing.

- Overview & public API: [README.md](README.md) · [README_CN.md](README_CN.md)
- Protocol v1, versioning, capability bits and benchmarks: [docs/PROTOCOL.md](docs/PROTOCOL.md)
- Internals & architecture: [lib/DEVELOPER_GUIDE.md](lib/DEVELOPER_GUIDE.md)
- Build steps, API, config: [lib/USER_GUIDE.md](lib/USER_GUIDE.md)

## Repository Map

| Path | What it is | Read before editing |
|------|------------|---------------------|
| `CMakeLists.txt` | Top-level build (adds `lib/`) | DEVELOPER_GUIDE §6 |
| `lib/` | Core C protocol stack — the product | DEVELOPER_GUIDE §2 |
| `lib/include/atcp/` | Public headers; `atcp.h` is the unified API | DEVELOPER_GUIDE §2 |
| `lib/src/atcp.c` | API integration layer — only file wiring all layers | DEVELOPER_GUIDE §3.3 |
| `lib/src/common/` | FFT, complex math, ring buffer, PRNG (bottom) | DEVELOPER_GUIDE §5.1 |
| `lib/src/physical/` | Differential signaling, AGC, CFO/SFO | DEVELOPER_GUIDE §5.2 |
| `lib/src/modulation/` | OFDM, QAM, training, frame sync, channel est. | DEVELOPER_GUIDE §5.3 |
| `lib/src/coding/` | Reed-Solomon FEC, CRC32, GF(256) | DEVELOPER_GUIDE §5.4 |
| `lib/src/link/` | Framing, handshake, ARQ, ACK, heartbeat | DEVELOPER_GUIDE §5.5 |
| `lib/tests/` | Unit + end-to-end loopback tests (CTest) | DEVELOPER_GUIDE §7 |
| `simulator/SimCommon/` | C# loopback, channel, application records and transfer queues | DEVELOPER_GUIDE §11 |
| `simulator/SimControlCenter/` | WPF workspace, independent monitors, sweeps and self-tests | README "Simulator" · DEVELOPER_GUIDE §11 |

## Key Commands

Run from the repository root. The core library is C/CMake; the simulator is .NET.

### Build the core library
```bash
# Shared library (default) — produces atcp.dll
cmake -B build
cmake --build build --config Release

# Static library (ATCP::atcp exports ATCP_STATIC to consumers)
cmake -B build -DBUILD_SHARED_LIBS=OFF
cmake --build build --config Release
```

### Build & run tests
```bash
cmake -B build -DBUILD_TESTS=ON        # BUILD_TESTS defaults to ON
cmake --build build --config Release
ctest --test-dir build -C Release --no-tests=error --output-on-failure
```
See DEVELOPER_GUIDE §7 for the CTest inventory, extended runs and adding tests.

### Build & run the simulator (Windows, .NET 9 SDK)
```bash
# atcp.dll must exist first (see "Build the core library")
dotnet build simulator/ATCP.Simulator.sln -c Release

# One-click alternative — incrementally builds the matching DLL via CMake:
simulator/build.bat        # optional: build.bat Debug | build.bat lib
```
Component roles and start-up order: README "Simulator" · DEVELOPER_GUIDE §11.

## High-Risk Areas — Read First

### 1. Layered dependency rules (do not violate)
The stack is strictly layered; breaking this couples modules and is the fastest
way to introduce regressions. See DEVELOPER_GUIDE §3.2.
- **Upper depends on lower only**: Link → Coding → Modulation → Physical. Reverse
  calls are forbidden.
- **`common/` is the bottom**: every layer may call it; it calls no one.
- **`atcp.c` is the single integration point** — the only file that wires layers
  together. New cross-layer behavior belongs here, not inside a layer.
- Adding source files needs no CMake edit (`GLOB_RECURSE`); just drop the `.c`
  into the right `src/` subdirectory (DEVELOPER_GUIDE §6.2).

### 2. Native library ↔ simulator boundary
The C# simulator is a *consumer* of the native core, not part of it. See README
"Simulator" and DEVELOPER_GUIDE §11.
- Rebuild **`atcp.dll` before the simulator**. Check `SimCommon/AtcpLib.cs`
  for native entry points and `SimCommon/AtcpNative.cs` for ABI layouts.
- The GUI loads two isolated DLL modules in one process. Drive both on one
  simulation thread. Each module has a shared FFT table and scratch space.
- See USER_GUIDE §3 and §5 for per-channel callback counts, dynamic audio
  buffers, the 8192-byte submission limit, backpressure and session changes.

## Conventions & Extending

- Style: C99 only, 4-space indent, `atcp_` / `ATCP_` naming. Full rules:
  DEVELOPER_GUIDE §8.
- Errors: fail-fast, return `atcp_status_t` (`ATCP_OK` = 0, negatives on error).
- Extending (new QAM order, frame type, FFT backend, platform port):
  DEVELOPER_GUIDE §9.
- Known limits — check before assuming a bug: DEVELOPER_GUIDE §12.

## Agent Etiquette

- Prefer editing existing files; match each module's comment language (CN/EN).
  Do not reformat unrelated code.
- After changing core `lib/` code, build and run the tests above before claiming
  success. After changing anything the simulator calls, rebuild `atcp.dll` first.
- Keep this file a navigation map: when structure changes, update the pointers
  here instead of pasting content from the guides.
