/* macOS sampling from Mach, sysctl, libproc and IOKit. Wire format and delivery: server/common.
 * Runs as root (LaunchDaemon) so every process is readable; as a user it sees only its own. */
#include <CoreFoundation/CoreFoundation.h>
#include <IOKit/IOKitLib.h>
#include <IOKit/storage/IOBlockStorageDriver.h>
#include <libproc.h>
#include <mach/mach.h>
#include <mach/mach_time.h>
#include <net/if.h>
#include <net/if_dl.h>
#include <net/if_types.h>
#include <net/route.h>
#include <pwd.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/proc_info.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/statvfs.h>
#include <sys/sysctl.h>
#include <time.h>
#include <unistd.h>
#include "server.h"

static mach_port_t host;
static mach_timebase_info_data_t timebase;
static int rich_names=1;
static uid_t self_uid;
static uint8_t core_kind[MAX_CORES];
static uint16_t physical_cores[3];
static ProcList lists[2]; static int cur;
static struct { CpuTicks cpus[MAX_CORES+1]; uint64_t user, sys, rx, tx, rd, wr; double time; int valid; } prev;

static int sysctl_int(const char *name) { int v=0; size_t size=sizeof v; return sysctlbyname(name,&v,&size,NULL,0)?-1:v; }

/* Apple Silicon: each IODeviceTree cpu node names its cluster ("P" for the fastest level,
 * "E" or "M" for the other). Accepted only if the counts match hw.perflevel0/1; otherwise
 * every CPU stays unknown rather than guessed from numbering. */
static void read_topology(void) {
    if(sysctl_int("hw.nperflevels")!=2) return;
    io_registry_entry_t cpus=IORegistryEntryFromPath(MACH_PORT_NULL,"IODeviceTree:/cpus");
    if(!cpus) return;
    io_iterator_t it; int counts[3]={0};
    if(IORegistryEntryGetChildIterator(cpus,kIODeviceTreePlane,&it)==KERN_SUCCESS) {
        io_registry_entry_t cpu;
        while((cpu=IOIteratorNext(it))) {
            CFTypeRef type=IORegistryEntryCreateCFProperty(cpu,CFSTR("cluster-type"),kCFAllocatorDefault,0);
            CFTypeRef id=IORegistryEntryCreateCFProperty(cpu,CFSTR("logical-cpu-id"),kCFAllocatorDefault,0);
            int logical=-1; char letter=0;
            if(id&&CFGetTypeID(id)==CFNumberGetTypeID()) CFNumberGetValue(id,kCFNumberIntType,&logical);
            if(type&&CFGetTypeID(type)==CFDataGetTypeID()&&CFDataGetLength(type)>0) letter=(char)CFDataGetBytePtr(type)[0];
            if(logical>=0&&logical<MAX_CORES&&letter) {
                uint8_t kind=letter=='P'?CORE_P:(letter=='E'||letter=='M')?CORE_E:CORE_UNKNOWN;
                core_kind[logical]=kind; counts[kind]++;
            }
            if(type) CFRelease(type);
            if(id) CFRelease(id);
            IOObjectRelease(cpu);
        }
        IOObjectRelease(it);
    }
    IOObjectRelease(cpus);
    if(counts[CORE_UNKNOWN]||counts[CORE_P]!=sysctl_int("hw.perflevel0.logicalcpu")||counts[CORE_E]!=sysctl_int("hw.perflevel1.logicalcpu")) {
        memset(core_kind,0,sizeof core_kind); return;
    }
    int p=sysctl_int("hw.perflevel0.physicalcpu"),e=sysctl_int("hw.perflevel1.physicalcpu");
    physical_cores[CORE_P]=p>0?(uint16_t)p:0; physical_cores[CORE_E]=e>0?(uint16_t)e:0;
}

static unsigned read_cpus(CpuTicks *cpus,uint64_t *user,uint64_t *sys) {
    natural_t n=0; processor_info_array_t info; mach_msg_type_number_t size;
    if(host_processor_info(host,PROCESSOR_CPU_LOAD_INFO,&n,&info,&size)!=KERN_SUCCESS) return 0;
    processor_cpu_load_info_t load=(processor_cpu_load_info_t)info;
    for(natural_t i=0;i<n;i++) {
        const unsigned *t=load[i].cpu_ticks;
        CpuTicks c={(uint64_t)t[CPU_STATE_USER]+t[CPU_STATE_SYSTEM]+t[CPU_STATE_IDLE]+t[CPU_STATE_NICE],t[CPU_STATE_IDLE]};
        cpus[0].total+=c.total; cpus[0].idle+=c.idle;
        *user+=(uint64_t)t[CPU_STATE_USER]+t[CPU_STATE_NICE]; *sys+=t[CPU_STATE_SYSTEM];
        if(i<MAX_CORES) cpus[i+1]=c;
    }
    vm_deallocate(mach_task_self(),(vm_address_t)info,size*sizeof(integer_t));
    return n;
}

/* Activity Monitor's definitions: used = app (internal − purgeable) + wired + compressed. */
static void read_memory(Stats *s) {
    uint64_t total=0; size_t size=sizeof total; sysctlbyname("hw.memsize",&total,&size,NULL,0);
    s->mem_total=total;
    vm_statistics64_data_t vm; mach_msg_type_number_t count=HOST_VM_INFO64_COUNT; vm_size_t page=0;
    if(host_page_size(host,&page)==KERN_SUCCESS&&host_statistics64(host,HOST_VM_INFO64,(host_info64_t)&vm,&count)==KERN_SUCCESS) {
        uint64_t app=vm.internal_page_count>vm.purgeable_count?vm.internal_page_count-vm.purgeable_count:0;
        uint64_t used=(app+vm.wire_count+vm.compressor_page_count)*(uint64_t)page;
        s->mem_available=total>used?total-used:0;
        s->mem_free=(uint64_t)(vm.free_count>vm.speculative_count?vm.free_count-vm.speculative_count:0)*page;
        s->mem_cached=((uint64_t)vm.external_page_count+vm.purgeable_count)*page;   /* "Cached Files" */
    }
    struct xsw_usage swap; size=sizeof swap;
    if(!sysctlbyname("vm.swapusage",&swap,&size,NULL,0)) { s->swap_total=swap.xsu_total; s->swap_free=swap.xsu_avail; }
}

/* Physical NICs: Ethernet-type interfaces named en* (Ethernet, Wi-Fi, Thunderbolt ports).
 * Skips bridges, utun (VPN/Tailscale), awdl/llw, VM vmenet and Apple-internal anpi links.
 * NET_RT_IFLIST2 carries 64-bit counters; getifaddrs() wraps at 4 GiB. */
static void read_network(uint64_t *rx,uint64_t *tx) {
    int mib[]={CTL_NET,PF_ROUTE,0,0,NET_RT_IFLIST2,0}; size_t size=0;
    static char *buf; static size_t cap;
    if(sysctl(mib,6,NULL,&size,NULL,0)) return;
    size+=size/8;
    if(size>cap) { char *grown=realloc(buf,size); if(!grown) return; buf=grown; cap=size; }
    size=cap; if(sysctl(mib,6,buf,&size,NULL,0)) return;
    for(char *p=buf;p<buf+size;) {
        struct if_msghdr *m=(struct if_msghdr*)p; if(!m->ifm_msglen) break;
        if(m->ifm_type==RTM_IFINFO2) {
            struct if_msghdr2 *m2=(struct if_msghdr2*)m;
            struct sockaddr_dl *dl=(struct sockaddr_dl*)(m2+1);
            if(m2->ifm_data.ifi_type==IFT_ETHER&&dl->sdl_family==AF_LINK&&dl->sdl_nlen>=3&&!memcmp(dl->sdl_data,"en",2)) {
                *rx+=m2->ifm_data.ifi_ibytes; *tx+=m2->ifm_data.ifi_obytes;
            }
        }
        p+=m->ifm_msglen;
    }
}

/* Every IOBlockStorageDriver: one per physical disk (APFS volumes are not drivers, so no
 * double counting); mounted disk images also have one. */
static int64_t dict_number(CFDictionaryRef d,CFStringRef key) {
    int64_t v=0; CFNumberRef n=CFDictionaryGetValue(d,key);
    if(n&&CFGetTypeID(n)==CFNumberGetTypeID()) CFNumberGetValue(n,kCFNumberSInt64Type,&v);
    return v>0?v:0;
}
static void read_disks(uint64_t *rd,uint64_t *wr) {
    io_iterator_t it;
    if(IOServiceGetMatchingServices(MACH_PORT_NULL,IOServiceMatching(kIOBlockStorageDriverClass),&it)!=KERN_SUCCESS) return;
    io_registry_entry_t d;
    while((d=IOIteratorNext(it))) {
        CFDictionaryRef st=IORegistryEntryCreateCFProperty(d,CFSTR(kIOBlockStorageDriverStatisticsKey),kCFAllocatorDefault,0);
        if(st) {
            if(CFGetTypeID(st)==CFDictionaryGetTypeID()) {
                *rd+=(uint64_t)dict_number(st,CFSTR(kIOBlockStorageDriverStatisticsBytesReadKey));
                *wr+=(uint64_t)dict_number(st,CFSTR(kIOBlockStorageDriverStatisticsBytesWrittenKey));
            }
            CFRelease(st);
        }
        IOObjectRelease(d);
    }
    IOObjectRelease(it);
}

static void read_processes(ProcList *list) {
    static pid_t *pids; static size_t pid_cap;
    int n=proc_listallpids(NULL,0); if(n<=0) return;
    size_t want=(size_t)n+256;
    if(want>pid_cap) { pid_t *grown=realloc(pids,want*sizeof *pids); if(!grown) return; pids=grown; pid_cap=want; }
    n=proc_listallpids(pids,(int)(pid_cap*sizeof *pids)); if(n<=0) return;
    for(int i=0;i<n;i++) {
        struct proc_taskallinfo info;
        /* Fails for zombies, exiting processes and, without root, other users' processes. */
        if(proc_pidinfo(pids[i],PROC_PIDTASKALLINFO,0,&info,sizeof info)!=(int)sizeof info) continue;
        Proc *p=proc_push(list); p->pid=(uint32_t)pids[i];
        /* Task times are Mach absolute units (ticks on Apple Silicon, ns on Intel). */
        uint64_t mach=info.ptinfo.pti_total_user+info.ptinfo.pti_total_system;
        p->cpu_ns=(uint64_t)((double)mach*timebase.numer/timebase.denom);
        p->rss=info.ptinfo.pti_resident_size;
        p->start=info.pbsd.pbi_start_tvsec*1000000ULL+info.pbsd.pbi_start_tvusec; /* µs since epoch */
        const char *name=rich_names&&info.pbsd.pbi_name[0]?info.pbsd.pbi_name:info.pbsd.pbi_comm;
        snprintf(p->name,NAME_LEN,"%s",name);
        p->uid=info.pbsd.pbi_uid;
    }
}

/* p_name holds 32 bytes; a name that fills it is cut, so use the executable's basename.
 * Never arguments. Other human users' processes get @user; the console user's and
 * system accounts' (uid < 501) do not. */
static void display_name(Proc *p) {
    uid_t uid=(uid_t)p->uid;
    char name[NAME_LEN]; snprintf(name,sizeof name,"%s",p->name);
    if(rich_names&&strlen(name)>=2*MAXCOMLEN-1) {
        char path[PROC_PIDPATHINFO_MAXSIZE];
        if(proc_pidpath((int)p->pid,path,sizeof path)>0) { char *base=strrchr(path,'/'); if(base&&base[1]) snprintf(name,sizeof name,"%s",base+1); }
    }
    struct stat console; uid_t owner=stat("/dev/console",&console)?self_uid:console.st_uid;
    if(rich_names&&uid>=501&&uid!=owner&&uid!=self_uid&&uid!=(uid_t)-2) {
        static uid_t last_uid=(uid_t)-1; static char last_user[32];
        if(uid!=last_uid) {
            struct passwd *pw=getpwuid(uid);
            if(pw) snprintf(last_user,sizeof last_user,"%s",pw->pw_name); else snprintf(last_user,sizeof last_user,"%u",(unsigned)uid);
            last_uid=uid;
        }
        size_t len=strlen(name); if(len+2+strlen(last_user)<sizeof name) snprintf(name+len,sizeof name-len,"@%s",last_user);
    }
    for(size_t i=0;name[i];i++) if((unsigned char)name[i]<32||name[i]==127) name[i]='?';
    memset(p->name,0,NAME_LEN); memcpy(p->name,name,strlen(name));
}

int platform_init(void) {
    host=mach_host_self(); self_uid=getuid();
    if(mach_timebase_info(&timebase)!=KERN_SUCCESS||!timebase.denom) return 1;
    read_topology(); return 0;
}
int platform_option(const char *arg) { if(strcmp(arg,"--plain-names")) return 0; rich_names=0; return 1; }
const char *platform_usage(void) { return "[--plain-names] "; }
const char *platform_describe(void) { return rich_names?"process names, macOS":"comm names, macOS"; }
void platform_reset(void) { prev.valid=0; }
/* SO_NWRITE: bytes still in the send buffer, which TCP keeps until they are acknowledged. */
int platform_unacked(int fd) { int queued=0; socklen_t size=sizeof queued; return getsockopt(fd,SOL_SOCKET,SO_NWRITE,&queued,&size)<0?-1:queued; }
/* No IP_FREEBIND here: a Tailscale address that is not up yet fails to bind and launchd
 * restarts the collector until it is. */
void platform_listener(int fd) { int yes=1; setsockopt(fd,SOL_SOCKET,SO_NOSIGPIPE,&yes,sizeof yes); }

void platform_sample(Stats *s,double now) {
    double elapsed=now-prev.time; int ready=prev.valid&&elapsed>0; s->ready=ready;
    CpuTicks cpus[MAX_CORES+1]={{0}}; uint64_t user=0,sys=0;
    unsigned n=read_cpus(cpus,&user,&sys);
    s->cpu_count=n; s->cpu_slots=n>MAX_CORES?MAX_CORES:n;
    if(ready) {
        s->cpu_busy=cpu_busy(cpus[0],prev.cpus[0]);
        uint64_t d=delta(cpus[0].total,prev.cpus[0].total);
        if(d) { s->cpu_user=(uint32_t)(100000.0*delta(user,prev.user)/d); s->cpu_system=(uint32_t)(100000.0*delta(sys,prev.sys)/d); }
    }
    for(unsigned i=0;i<s->cpu_slots;i++) {
        s->cpu_percent[i]=ready&&prev.cpus[i+1].total?(uint16_t)(cpu_busy(cpus[i+1],prev.cpus[i+1])/10):0;
        s->cpu_class[i]=core_kind[i];
    }
    s->p_cores=physical_cores[CORE_P]; s->e_cores=physical_cores[CORE_E];
    read_memory(s);

    uint64_t rx=0,tx=0,rd=0,wr=0; read_network(&rx,&tx); read_disks(&rd,&wr);
    if(ready) {
        s->net_rx=(uint64_t)(delta(rx,prev.rx)/elapsed); s->net_tx=(uint64_t)(delta(tx,prev.tx)/elapsed);
        s->disk_read=(uint64_t)(delta(rd,prev.rd)/elapsed); s->disk_write=(uint64_t)(delta(wr,prev.wr)/elapsed);
    }
    /* "/" is the sealed system snapshot; the Data volume shares its container's space. */
    static double fs_checked; static uint64_t fs_total,fs_avail;
    if(!fs_checked||now-fs_checked>=30) {
        struct statvfs fs;
        if(!statvfs("/System/Volumes/Data",&fs)||!statvfs("/",&fs)) { fs_total=(uint64_t)fs.f_blocks*fs.f_frsize; fs_avail=(uint64_t)fs.f_bavail*fs.f_frsize; }
        fs_checked=now;
    }
    s->fs_total=fs_total; s->fs_avail=fs_avail;
    struct timeval boot; size_t size=sizeof boot;
    if(!sysctlbyname("kern.boottime",&boot,&size,NULL,0)) { time_t t=time(NULL); s->uptime=t>boot.tv_sec?(uint64_t)(t-boot.tv_sec):0; }

    ProcList *before=&lists[cur]; cur^=1; ProcList *list=&lists[cur]; list->count=0;
    read_processes(list); procs_finish(list,ready?before:NULL,elapsed);
    s->processes=(uint32_t)list->count;
    procs_top(list,s->top_cpu,s->top_rss);
    for(int k=0;k<2*TOP_K;k++) {
        Proc *p=k<TOP_K?s->top_cpu[k]:s->top_rss[k-TOP_K]; if(!p) continue;
        /* Name each process once even if it is in both lists. */
        int seen=0; for(int j=0;j<k;j++) if((j<TOP_K?s->top_cpu[j]:s->top_rss[j-TOP_K])==p) seen=1;
        if(!seen) display_name(p);
    }

    memcpy(prev.cpus,cpus,sizeof cpus); prev.user=user; prev.sys=sys;
    prev.rx=rx; prev.tx=tx; prev.rd=rd; prev.wr=wr; prev.time=now; prev.valid=1;
}
