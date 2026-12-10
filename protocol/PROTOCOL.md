# Remote Stats wire format v2

One server-to-client **1024-byte frame** every 2000 ms by default. No client requests,
JSON, HTTP/2, generated runtime, compression, heap objects, or variable-size fields
on the wire. All integers are **unsigned little-endian**, encoded byte-by-byte;
this is not a dumped C struct. A connection is a byte stream: consumers must buffer
partial reads, split coalesced frames, validate header/version/size, and reconnect
on malformed data. SSH supplies encryption, host verification, authentication,
and integrity. The collector binds IPv4 loopback, port 47391, plus any `--bind`
addresses (e.g. a Tailscale IP for direct clients, which then rely on Tailscale for
encryption and access control).

## Header (384 bytes)

| Offset | Type | Meaning |
|---:|---|---|
| 0 | char[4] | `RST1` |
| 4 | u16 | Protocol version: 2 (Mac client also reads v1) |
| 6 | u16 | Frame size: 1024 |
| 8 | u64 | Sequence, resets when server restarts |
| 16 | u64 | Unix time, milliseconds |
| 24 | u32 | Sampling interval, milliseconds |
| 28 | u32 | Online logical CPU count |
| 32 | u32 | CPU percent × 1000, all CPUs normalized to 100% |
| 36 | u32 | Number of readable processes |
| 40,48 | u64 each | MemTotal, MemAvailable, bytes |
| 56,64 | u64 each | SwapTotal, SwapFree, bytes |
| 72,80 | u64 each | Physical NIC RX, TX bytes/sec |
| 88,96 | u64 each | Physical block-device read, write bytes/sec |
| 104,112 | u64 each | Root filesystem total, available bytes |
| 120 | u64 | Uptime, seconds |
| 128,132,136 | u32 each | 1/5/15 minute load × 1000 |
| 140 | u32 | Flags: bit 0 means interval deltas are ready |
| 144 | u64 | Collector wall duration, microseconds |
| 152 | char[64] | NUL-padded hostname (max 63 bytes) |
| 216 | u16[64] | Bits 0–13: logical CPU percent × 100; bits 14–15: class (0 unknown, 1 P, 2 E, 3 offline). Slots correspond to OS CPU IDs 0–63 (Linux CPU ID, macOS logical CPU ID) |
| 344 | u32 | Highest encoded CPU ID + 1, max 64; offline holes have class 3 |
| 348,352 | u32 each | User, system CPU percent × 1000 |
| 356,364,372 | u64 each | MemFree, Cached, Buffers bytes |
| 380,382 | u16 each | P-core and E-core physical counts among encoded CPUs; 0 if unknown |

## Process slots (640 bytes)

Offsets 384–703: top five by interval CPU; offsets 704–1023: top five by RSS.
Each 64-byte slot contains:

| Relative offset | Type | Meaning |
|---:|---|---|
| 0 | u32 | PID (0 indicates an unused slot) |
| 4 | u32 | CPU percent × 1000; 100% = one logical CPU |
| 8 | u64 | Resident memory bytes (RSS) |
| 16 | u64 | Opaque process start time (Linux: boot ticks; macOS: µs since epoch); with the PID it protects against PID reuse |
| 24 | char[40] | NUL-padded process comm, max 39 bytes |

Process names start from `comm` in `/proc/PID/stat`, never full command lines (which
can expose secrets). Only the ten published processes are then renamed, cached by
PID + start time: the innermost systemd `*.service` from `/proc/PID/cgroup` wins
(e.g. `api-gateway` instead of `node-MainThread`); otherwise, when `comm` is
truncated (15 bytes), versioned, or a `-MainThread` alias, the executable basename
is used (a version-named binary shows its directory, e.g. `some-tool`). If the exe
link is unreadable (sandboxed service), argv[0] up to its first space is used. On
WSL, `/init` personas show as `wsl:plan9`, `wsl:Relay`, … Other human users'
processes get an `@user` suffix. `--plain-names` restores raw `comm`. A process absent from the previous sample has CPU=0 until its next sample.
The first frame after an idle period is a warmup sample (flag 0).

## Metrics and bounds

- CPU uses `/proc/stat` deltas; excludes idle and I/O wait from busy time and does
  not double-count guest ticks. Per-process CPU uses utime+stime with USER_HZ and
  monotonic elapsed time. PID and start time must both match the previous sample.
- Memory used = MemTotal − MemAvailable. Page cache and buffers overlap available;
  they are informative values, not additive slices. RSS can double-count shared pages.
- Network includes NICs with a `/sys/class/net/NAME/device` entry, excluding bridge,
  loopback, veth, VPN duplication. Pure virtual-only hosts may show zero NIC traffic.
- Disk includes whole physical devices in `/sys/block`, skipping partitions, loop,
  ram, device-mapper and md aggregates to avoid double counting.
- Root capacity is refreshed at most once per 30 seconds; no recursive directory scans.
- At most eight clients. Shared samples, O(processes × log(processes)) CPU bookkeeping,
  O(processes × K) top selection, reusable process buffers. No threads/subprocesses in
  the collector, no sampling with no clients. Sampling never waits for a client.
- Delivery is latest-wins per client (a mailbox, not a queue). A frame is sent only
  when the client's previous frame has been acknowledged (Linux `SIOCOUTQ`, macOS
  `SO_NWRITE` is 0); otherwise
  the newest sample replaces the undelivered one and is retried every 100 ms. A stalled
  path (sleep, VPN re-route, frozen reader) therefore never builds a backlog of old
  frames: when it recovers, the next frame is current. A client that cannot take a
  frame for 3 intervals (at least 10 s) is disconnected and reconnects by itself.
- 1024 bytes / 2 sec = 512 bytes/sec application payload per client. SSH adds overhead.
  No claim is made that a custom wire format alone improves overall CPU materially;
  `/proc` traversal and refresh frequency dominate. This deliberately chooses a
  smaller implementation over FlatBuffers/gRPC for one bounded message type.

Linux source semantics: https://www.kernel.org/doc/html/latest/filesystems/proc.html

## Hybrid topology (v2)

The server caches `/sys/bus/event_source/devices/cpu_core/cpus` (P threads) and
`cpu_atom/cpus` (E threads) at startup. Physical cores are deduplicated by package
ID and core ID from CPU topology sysfs. These kernel-reported classes are used
instead of CPU numbering assumptions, SMT or clock-rate heuristics. Restart the
collector after changing the online CPU topology. Unknown systems remain neutral;
o P/E split is invented when metadata is unavailable.

P and E percentages are the arithmetic mean busy percentage of their respective
online logical CPUs. They are not percentages of total host capacity, and do not
sum to total CPU. The total remains the aggregate `/proc/stat` utilization over all
logical CPUs. P-core Hyper-Threading siblings are displayed as separate bars.
CPU numbering and physical core counts are discovered from the host rather than
assumed from the processor model.

V1 clients must be upgraded before the V2 server; they reject version 2 rather
than misinterpreting tagged CPU values. The updated client accepts both versions.
The frame is still exactly 1024 bytes and does not add collection-time sysfs reads.
Kernel hybrid documentation: https://git.kernel.org/pub/scm/linux/kernel/git/torvalds/linux.git/tree/tools/perf/Documentation/intel-hybrid.txt

## macOS collector

Same frame and delivery; only the sources differ (`server/macos/collector.c`):

- CPU: `host_processor_info` per-CPU ticks (user+nice, system, idle). Classes come from
  each `IODeviceTree:/cpus` node's `cluster-type` (`P` → class 1, `E`/`M` → class 2),
  accepted only if the counts match `hw.perflevel0/1.logicalcpu`; physical counts are
  `hw.perflevelN.physicalcpu`.
- Memory: `hw.memsize`; available = total − (internal − purgeable + wired + compressed)
  pages, as Activity Monitor's Memory Used. MemFree = free − speculative; Cached = file
  backed + purgeable; Buffers = 0. Swap from `vm.swapusage`.
- Network: 64-bit `NET_RT_IFLIST2` counters of Ethernet-type `en*` interfaces (wired,
  Wi-Fi, Thunderbolt); skips bridges, `utun`, `awdl`/`llw`, VM and internal links.
- Disk: bytes read/written of every `IOBlockStorageDriver` (physical disks and mounted
  disk images; APFS volumes are not counted twice).
- Root capacity: `/System/Volumes/Data`. Uptime: `kern.boottime`.
- Processes: `proc_listallpids` + `PROC_PIDTASKALLINFO` (Mach time converted with
  `mach_timebase_info`). Names are `p_name` (32 bytes), or the executable basename when
  that is full; other human users' processes get `@user` (not the console user's).
  Without root only the caller's processes are readable, hence the LaunchDaemon.
- No `IP_FREEBIND`: a Tailscale address that is not up yet fails to bind, and launchd
  restarts the collector until it does.
