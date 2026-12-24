# ATCP — Audio Transmission Control Protocol

[![Language](https://img.shields.io/badge/language-C99-blue.svg)]()
[![Build](https://img.shields.io/badge/build-CMake%203.10%2B-green.svg)]()
[![License](https://img.shields.io/badge/license-MIT-lightgrey.svg)](LICENSE)

[中文](README_CN.md) | **English**

ATCP is a dependency-free C99 library for sending ordered bytes in both directions over an audio connection between a PC and an MCU. The host supplies playback, capture and a monotonic millisecond clock. There is also a Windows simulator for testing the complete link without hardware.

```text
PC playback  ──►  MCU ADC       PC initiates with atcp_connect()
PC capture   ◄──  MCU DAC       MCU listens with atcp_accept()
```

[Using the library](lib/USER_GUIDE.md) · [Architecture](lib/DEVELOPER_GUIDE.md) · [Protocol and measurements](docs/PROTOCOL.md)

## What changed

- OFDM supports QPSK and 16, 64, 256, 512, 1024, 2048 and 4096-QAM. Data frames describe their own modulation. Handshakes and standalone acknowledgements use QPSK.
- Each frame groups up to three independent Reed–Solomon codewords per burst. A damaged word can be retransmitted by itself. Short control messages and small data packets omit known padding.
- The eight-slot receive window provides backpressure. Acknowledgements can travel with reverse data, and probes recover lost window updates.
- The receiver checks the training sequence, estimates noise from two separate observations and tracks sampling clock drift. Rate selection accounts for whole OFDM symbols. A higher order with the same airtime gets skipped.
- Protocol version `1` uses a four-message handshake. It carries the version, physical profile, supported and required feature masks, rate limits and session identifiers. Unknown versions and missing required features are rejected. Applications must start a fresh stream when `session_id` changes.

## Build and test

Run these commands at the repository root with a C99 compiler and CMake. The project declares CMake 3.10 as its minimum. The command examples use a recent CMake with `-S`, `--test-dir` and `--install`.

```sh
cmake -S . -B build -DBUILD_SHARED_LIBS=ON -DBUILD_TESTS=ON -DCMAKE_BUILD_TYPE=Release
cmake --build build --config Release
ctest --test-dir build -C Release --no-tests=error --output-on-failure
cmake --install build --config Release --prefix out/package
```

For an embedded or static build, use a separate build tree.

```sh
cmake -S . -B out/static -DBUILD_SHARED_LIBS=OFF -DBUILD_TESTS=ON -DCMAKE_BUILD_TYPE=Release
cmake --build out/static --config Release
ctest --test-dir out/static -C Release --no-tests=error --output-on-failure
```

A consuming CMake project can call `add_subdirectory` on this checkout, or set `CMAKE_PREFIX_PATH` to the installation prefix and use the installed target.

```cmake
find_package(ATCP CONFIG REQUIRED)
target_link_libraries(my_device PRIVATE ATCP::atcp)
```

The target propagates `ATCP_STATIC` for static consumers. Define it manually if linking a static archive outside CMake. The installable API consists of `atcp.h`, `types.h`, `config.h` and `platform.h` in `include/atcp`. The other headers under `lib/include/atcp` are for source-tree tests and require internal symbols.

## Integrate

Zero-initialize `atcp_platform_t` and set the audio callbacks, clock and `user_data`. Use `atcp_config_validate` before creating a link and `atcp_memory_required` to size its single allocation. ATCP processes one symbol at a time. The default mono instance uses 32,504 bytes on Windows x64, plus shared tables, scratch space and stack. For a platform memory pool, set `-DATCP_NO_HEAP=ON` and provide both allocation callbacks. See the [platform guide](lib/USER_GUIDE.md).

```c
#include <atcp/atcp.h>

atcp_instance_t *open_link(const atcp_platform_t *io, int is_host)
{
    atcp_config_t cfg = atcp_config_default();
    cfg.tx_channels = is_host ? 2 : 1;
    atcp_instance_t *link = atcp_create(&cfg, io);
    if (!link) return NULL;
    atcp_status_t rc = is_host ? atcp_connect(link) : atcp_accept(link);
    if (rc != ATCP_OK) {
        atcp_destroy(link);
        return NULL;
    }
    return link;
}
```

1. Drive `atcp_tick` from one owner thread, including during idle periods and reconnects. Start with a 10 ms cadence for the default 44.1 kHz profile. Keep the callbacks nonblocking and avoid re-entry.
2. Audio counts are samples **per channel**. Output is interleaved `[x, -x]` or mono `[x]`. Input is mono baseband. Callbacks may accept a prefix or return zero. Negative or oversized counts are I/O errors.
3. Once connected, submit 1 to `ATCP_MAX_SEND_BYTES` (8192) bytes. On `ATCP_ERR_BUSY`, retain the bytes and retry after more ticks. Success confirms a local copy. Read the ordered stream with `atcp_recv` until `ATCP_ERR_BUFFER_EMPTY`. One send may require multiple reads.
4. Inspect `atcp_get_stats` and `atcp_get_diagnostics` on the owner thread. Call `atcp_destroy` when finished. See [the standalone public API test](lib/tests/test_public_api.c) for runnable callbacks and error handling.

ATCP uses a shared FFT table and scratch space. Use one active endpoint per loaded library and serialize calls. CRC and session identifiers support accidental error detection and stale-frame rejection. Applications requiring authentication or confidentiality must provide them separately.

## Choosing a profile

The default uses 512 FFT points, 32 cyclic-prefix samples, bins 2–200, two training symbols, 48 parity bytes and adaptive modulation starting at 16-QAM. The default ceiling is 1024. For experimental 2048 or 4096-QAM, raise `max_qam_order` on both endpoints. To force that order, set `qam_order` to match and `adaptive_modulation` to zero.

A clean, paced native loopback with 32 KiB in 2048-byte submissions measured **39.0 kbps at 64-QAM**, **49.2 kbps at 256, 512 or 1024-QAM** with 199 carriers, and **55.4 kbps at 1024-QAM** with 204 carriers. At 227 carriers, 512-QAM can also fit three words in three payload symbols. Wider profiles require additional analog bandwidth. These are simulation results. PC audio hardware and MCU performance remain unverified. See [method and limitations](docs/PROTOCOL.md).

## Simulator

The .NET 9 WPF application uses a single simulation thread, two isolated native modules and in-memory sample FIFOs. Build the shared library first. On Windows, either build the solution directly or run the shortcut.

```powershell
dotnet build simulator/ATCP.Simulator.sln -c Release

simulator\build.bat            # Release (default)
simulator\build.bat Debug      # Debug config
simulator\build.bat lib        # Include all enabled native targets
simulator\build.bat --pause    # Always pause after build (for double-click use)
# build.bat auto-skips pause in CI or non-interactive shells.

$app = "simulator/SimControlCenter/bin/Release/net9.0-windows/SimControlCenter.dll"
dotnet $app                    # GUI
dotnet $app --channeltest      # Model, drift, PRBS and parser checks
dotnet $app --filetest         # Queueing, integrity and interrupted transfers
dotnet $app --livetest         # Mixed traffic, pause, cancellation and failure isolation
dotnet $app --uitest           # WPF windows, transfers and sweeps. Add --capture for previews
dotnet $app --selftest         # PRBS over a range of noise levels
dotnet $app --diagtest         # Sustained bidirectional traffic, multipath files and reconnection
```

The batch script incrementally builds the selected DLL when CMake is available. To use a different native build, pass `-p:AtcpNativePath=C:\absolute\path\atcp.dll` to `dotnet build`. The simulator checks the selected path during the build.

### Transfer and monitor at the same time

1. Drop files onto **PC → MCU** or **MCU → PC** in the transfer workspace (收发工作台), or select multiple files. Sending starts the simulator if needed. You can add files while it runs. Select a direction and press Enter in the text box to request an echo.
2. Click **↗** beside 链路监控 or 信道与频谱 to open the link monitor and spectrum in separate windows. Each supports pinning and freezing its own plots. Both continue to refresh when the main window is minimized and close when it exits. Select 信道参数 in the spectrum window to edit the shared channel.
3. Switch background traffic live between manual, periodic echo, downlink PRBS and bidirectional stress. Manual messages and files take priority. Each direction allows eight waiting files. The light bar tracks submission and the dark bar tracks reception. Completion requires a matching SHA-256 digest and a successful save.

Files go to `received/` beside the application by default. Choose another folder when no transfers are pending. Duplicate names get separate copies. Clearing history leaves saved files intact. After a reconnect, waiting files stay queued and an interrupted file can be retried from the beginning. Stopping cancels the queue.

| Main window shortcut | Action |
| --- | --- |
| `Ctrl+O` / `Ctrl+Shift+O` | Choose downlink / uplink files |
| `Ctrl+1` | Return to the transfer workspace from any window |
| `Ctrl+2` / `Ctrl+3` | Open or focus the link monitor / spectrum from any window |
| `F5` / `Shift+F5` | Start / stop |
| `Ctrl+L` | Toggle the searchable log |

### Compare performance

Select continuous sampling (使用连续采样) in connection settings (连接设置) to compare rates on the virtual sample clock. Fast loopback uses elapsed computer time. Edit sample rate or modulation while running and apply with a reconnect. Channel impairments and ADC settings take effect live.

Start a sweep directly from 性能测试. The simulator suspends manual submissions and channel editing, disables white noise during warm-up, then measures downlink PRBS. Bidirectional stress stays bidirectional if already selected. For 2048-byte submissions choose 2040 PRBS payload bytes plus the eight-byte header. Completion or cancellation restores the original traffic and channel settings and retains complete points for CSV export.

## License

[MIT](LICENSE)
