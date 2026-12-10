/* Shared collector core: wire encoding, delivery and process bookkeeping live in
 * server/common; each OS supplies the platform_* functions (server/linux, server/macos). */
#ifndef REMOTE_STATS_SERVER_H
#define REMOTE_STATS_SERVER_H
#include <stddef.h>
#include <stdint.h>

enum { FRAME_SIZE=1024, TOP_K=5, MAX_CORES=64, NAME_LEN=40 };
/* Per-CPU class on the wire. Never guessed: unknown unless the OS reports it. */
enum { CORE_UNKNOWN=0, CORE_P=1, CORE_E=2, CORE_OFFLINE=3 };

typedef struct { uint64_t total, idle; } CpuTicks;
/* Busy share between two readings, percent × 1000. */
uint32_t cpu_busy(CpuTicks now, CpuTicks before);
uint64_t delta(uint64_t now, uint64_t before);
double mono(void);

/* start is an opaque per-OS start time: together with pid it identifies a process. */
typedef struct { uint32_t pid, cpu, uid; uint64_t cpu_ns, start, rss; char name[NAME_LEN]; } Proc;
typedef struct { Proc *items; size_t count, cap; } ProcList;
/* Appends a zeroed entry; exits on allocation failure. */
Proc *proc_push(ProcList *list);
/* Sorts by PID and sets cpu (percent × 1000 of one CPU) from the previous list, if any. */
void procs_finish(ProcList *now, const ProcList *before, double elapsed);
void procs_top(ProcList *list, Proc *by_cpu[TOP_K], Proc *by_rss[TOP_K]);

typedef struct {
    int ready;                                   /* interval deltas are valid */
    uint32_t cpu_count, cpu_busy, cpu_user, cpu_system, processes;
    uint64_t mem_total, mem_available, mem_free, mem_cached, mem_buffers, swap_total, swap_free;
    uint64_t net_rx, net_tx, disk_read, disk_write; /* bytes/sec */
    uint64_t fs_total, fs_avail, uptime;
    unsigned cpu_slots;                          /* highest encoded CPU ID + 1 */
    uint16_t cpu_percent[MAX_CORES];             /* percent × 100 */
    uint8_t cpu_class[MAX_CORES];
    uint16_t p_cores, e_cores;                   /* physical counts, 0 if unknown */
    Proc *top_cpu[TOP_K], *top_rss[TOP_K];       /* named, owned by the platform */
} Stats;

/* ---- Implemented once per OS ---- */
int platform_init(void);                    /* before options; nonzero = fatal */
int platform_option(const char *arg);       /* 1 if a platform flag was consumed */
const char *platform_usage(void);
const char *platform_describe(void);        /* startup log suffix */
void platform_reset(void);                  /* clients gone: next sample is a warmup */
void platform_sample(Stats *s, double now); /* now is mono() */
int platform_unacked(int fd);               /* bytes sent but not yet acknowledged, -1 on error */
void platform_listener(int fd);             /* extra listener socket options */
#endif
