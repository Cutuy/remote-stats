/* Linux sampling from /proc and /sys (WSL included). Wire format and delivery: server/common. */
#include <ctype.h>
#include <dirent.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <pwd.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/statvfs.h>
#include <unistd.h>
#include <linux/sockios.h>
#include "server.h"

enum { NAME_CACHE=32 };
static long hz, pages;
/* 0 unknown, 1 performance, 2 efficiency. No frequency/SMT guesses. */
static uint8_t core_kind[MAX_CORES];
static uint16_t physical_cores[3];
/* WSL: set when the kernel reports Microsoft; tunes NIC selection and /init naming. */
static int wsl, rich_names=1;
static uid_t self_uid;
/* Previous sample; procs alternate between two reusable buffers. */
static ProcList lists[2]; static int cur;
static struct { CpuTicks cpus[MAX_CORES+1]; uint64_t user, sys, rx, tx, rd, wr; double time; int valid; } prev;

static FILE *openfile(const char *path) { return fopen(path,"re"); }
static int read_small(const char *path,char *out,size_t size) {
    int fd=open(path,O_RDONLY|O_CLOEXEC); if(fd<0) return -1;
    ssize_t n=read(fd,out,size-1); close(fd); if(n<0) return -1; out[n]=0; return (int)n;
}
static void read_cpu_list(const char *path,uint8_t kind) {
    FILE *f=openfile(path); if(!f) return;
    char line[4096]; char *ok=fgets(line,sizeof line,f); fclose(f); if(!ok) return;
    char *p=line;
    while(*p) {
        while(*p==','||isspace((unsigned char)*p)) p++;
        if(!*p) break;
        char *end; long first=strtol(p,&end,10); if(end==p||first<0) break; p=end;
        long last=first;
        if(*p=='-') { last=strtol(p+1,&end,10); if(end==p+1||last<first) break; p=end; }
        if(first<MAX_CORES) for(long id=first;id<=last&&id<MAX_CORES;id++) core_kind[id]=kind;
    }
}
static int read_topology_value(unsigned cpu,const char *name) {
    char path[180]; snprintf(path,sizeof path,"/sys/devices/system/cpu/cpu%u/topology/%s",cpu,name);
    FILE *f=openfile(path); int value=-1; if(f) { if(fscanf(f,"%d",&value)!=1) value=-1; fclose(f); } return value;
}
static void read_topology(void) {
    /* Kernel hybrid PMU CPU lists are authoritative and don't require perf access. */
    read_cpu_list("/sys/bus/event_source/devices/cpu_core/cpus",CORE_P);
    read_cpu_list("/sys/bus/event_source/devices/cpu_atom/cpus",CORE_E);
    int packages[MAX_CORES],ids[MAX_CORES];
    for(unsigned cpu=0;cpu<MAX_CORES;cpu++) {
        packages[cpu]=read_topology_value(cpu,"physical_package_id");
        ids[cpu]=read_topology_value(cpu,"core_id");
        if(!core_kind[cpu]||packages[cpu]<0||ids[cpu]<0) continue;
        int duplicate=0;
        for(unsigned j=0;j<cpu;j++) if(core_kind[j]==core_kind[cpu]&&packages[j]==packages[cpu]&&ids[j]==ids[cpu]) { duplicate=1; break; }
        if(!duplicate) physical_cores[core_kind[cpu]]++;
    }
}
static void read_processes(ProcList *list) {
    DIR *dir=opendir("/proc"); if(!dir) return;
    struct dirent *e;
    while((e=readdir(dir))) {
        if(!isdigit((unsigned char)e->d_name[0])) continue;
        char path[300], line[4096]; snprintf(path,sizeof path,"/proc/%s/stat",e->d_name);
        FILE *f=openfile(path); if(!f) continue;
        char *ok=fgets(line,sizeof line,f); fclose(f); if(!ok) continue;
        char *left=strchr(line,'('),*right=strrchr(line,')'); if(!left||!right||right<=left) continue;
        Proc *p=proc_push(list); p->pid=(uint32_t)strtoul(e->d_name,NULL,10);
        size_t len=(size_t)(right-left-1); if(len>NAME_LEN-1) len=NAME_LEN-1;
        memcpy(p->name,left+1,len);
        for(size_t i=0;i<len;i++) if((unsigned char)p->name[i]<32||p->name[i]==127) p->name[i]='?';
        /* Fields 3..24: comm can contain spaces and closing parentheses. */
        char *save=NULL,*token=strtok_r(right+2," ",&save); long long rss=0; uint64_t ticks=0;
        for(int field=3;token&&field<=24;field++,token=strtok_r(NULL," ",&save)) {
            if(field==14||field==15) ticks+=strtoull(token,NULL,10);
            if(field==22) p->start=strtoull(token,NULL,10);   /* boot ticks */
            if(field==24) rss=strtoll(token,NULL,10);
        }
        p->cpu_ns=ticks*(1000000000ULL/(uint64_t)hz);
        p->rss=rss>0?(uint64_t)rss*(uint64_t)pages:0;
    }
    closedir(dir);
}
static void read_cpus(CpuTicks *cpus,unsigned *slots,uint32_t *count,uint64_t *user,uint64_t *sys) {
    FILE *f=openfile("/proc/stat"); if(!f) return;
    char line[512]; unsigned n=0;
    while(fgets(line,sizeof line,f)) {
        if(strncmp(line,"cpu",3)) break;
        char label[16]; unsigned long long v[8]={0};
        if(sscanf(line,"%15s %llu %llu %llu %llu %llu %llu %llu %llu",label,&v[0],&v[1],&v[2],&v[3],&v[4],&v[5],&v[6],&v[7])<5) continue;
        int idx=label[3]?atoi(label+3)+1:0; if(idx>MAX_CORES) { n++; continue; }
        CpuTicks c={0}; for(int j=0;j<8;j++) c.total+=v[j]; c.idle=v[3]+v[4]; cpus[idx]=c;
        if(idx) { n++; if((unsigned)idx>*slots) *slots=(unsigned)idx; }
        /* Guest ticks are already in user/nice; don't double count them. */
        else { *user=v[0]+v[1]; *sys=v[2]+v[5]+v[6]; }
    }
    fclose(f); *count=n;
}
static void read_io(uint64_t *rx,uint64_t *tx,uint64_t *rd,uint64_t *wr) {
    FILE *f=openfile("/proc/net/dev"); char line[1024];
    if(f) { while(fgets(line,sizeof line,f)) {
        char name[64], path[150]; unsigned long long r,t;
        if(sscanf(line," %63[^:]: %llu %*u %*u %*u %*u %*u %*u %*u %llu",name,&r,&t)!=3) continue;
        snprintf(path,sizeof path,"/sys/class/net/%s/device",name);
        if(access(path,F_OK)) continue; /* Physical NICs only, avoids bridge/VPN double-counting. */
        if(wsl&&!strcmp(name,"loopback0")) continue; /* WSL mirrored-mode loopback has a device node. */
        *rx+=r; *tx+=t;
    } fclose(f); }
    f=openfile("/proc/diskstats");
    if(f) { while(fgets(line,sizeof line,f)) {
        char name[64],path[150]; unsigned long long r,w;
        if(sscanf(line,"%*u %*u %63s %*u %*u %llu %*u %*u %*u %llu",name,&r,&w)!=3) continue;
        snprintf(path,sizeof path,"/sys/block/%s",name);
        if(access(path,F_OK)||!strncmp(name,"loop",4)||!strncmp(name,"ram",3)||!strncmp(name,"dm-",3)||!strncmp(name,"md",2)) continue;
        *rd+=r*512; *wr+=w*512;
    } fclose(f); }
}
/*
 * Display names. comm is 15 bytes and often unhelpful ("node-MainThread",
 * version-named binaries, truncated daemons), so the ten published processes
 * are renamed from cheap metadata: their systemd service, else the executable
 * basename when comm looks truncated or generic. Never the command line, which
 * can contain secrets (WSL's own /init helpers are the one argv[0]-only case).
 * Only the top-10 are resolved, cached by PID+start time: steady state does no
 * extra reads.
 */
typedef struct { uint32_t pid; uint64_t start; char name[NAME_LEN]; } Named;
static Named name_cache[NAME_CACHE];
static unsigned name_next;
static int systemd_unit(uint32_t pid,char *out,size_t size) {
    char path[48],buf[1024]; snprintf(path,sizeof path,"/proc/%u/cgroup",pid);
    if(read_small(path,buf,sizeof buf)<=0) return 0;
    char *line=strstr(buf,"0::"); if(!line) return 0; line+=3;
    char *end=strchr(line,'\n'); if(end) *end=0;
    const char *best=NULL; size_t best_len=0;
    for(char *seg=line;seg&&*seg;) {
        char *slash=strchr(seg,'/'); size_t len=slash?(size_t)(slash-seg):strlen(seg);
        /* The innermost service wins; user@UID.service is the manager, not a workload. */
        if(len>8&&!memcmp(seg+len-8,".service",8)&&strncmp(seg,"user@",5)) { best=seg; best_len=len-8; }
        seg=slash?slash+1:NULL;
    }
    if(!best||!best_len) return 0;
    if(best_len>=size) best_len=size-1;
    memcpy(out,best,best_len); out[best_len]=0; return 1;
}
static int exe_name(uint32_t pid,char *out,size_t size) {
    char path[48],target[512]; snprintf(path,sizeof path,"/proc/%u/exe",pid);
    ssize_t n=readlink(path,target,sizeof target-1);
    if(n>0) { target[n]=0; char *deleted=strstr(target," (deleted)"); if(deleted) *deleted=0; }
    else {
        /* A sandboxed service (its own user namespace) cannot read exe links. Fall back
         * to argv[0] only, cut at the first space: never the arguments, and a
         * setproctitle()-style title collapses to its first word. */
        snprintf(path,sizeof path,"/proc/%u/cmdline",pid);
        if(read_small(path,target,sizeof target)<=0) return 0;
        target[strcspn(target," ")]=0;
    }
    char *base=strrchr(target,'/'); if(!base||!base[1]) return 0;
    /* Versioned installs (".../some-tool/1.2.3-…") read better as their directory. */
    if(isdigit((unsigned char)base[1])&&base>target) { *base=0; char *dir=strrchr(target,'/'); if(dir&&dir[1]) base=dir; }
    snprintf(out,size,"%s",base+1); return 1;
}
static void user_suffix(uint32_t pid,char *name,size_t size) {
    static uid_t last_uid=(uid_t)-1; static char last_user[32];
    char path[32]; struct stat st; snprintf(path,sizeof path,"/proc/%u",pid);
    /* Tag other people's processes; root and system daemons are self-evident. */
    if(stat(path,&st)||st.st_uid==self_uid||st.st_uid<1000||st.st_uid==65534) return;
    if(st.st_uid!=last_uid) {
        struct passwd *pw=getpwuid(st.st_uid);
        if(pw) snprintf(last_user,sizeof last_user,"%s",pw->pw_name); else snprintf(last_user,sizeof last_user,"%u",(unsigned)st.st_uid);
        last_uid=st.st_uid;
    }
    size_t len=strlen(name); if(len+2+strlen(last_user)<size) snprintf(name+len,size-len,"@%s",last_user);
}
static void display_name(Proc *p) {
    for(unsigned i=0;i<NAME_CACHE;i++) if(name_cache[i].pid==p->pid&&name_cache[i].start==p->start) { memcpy(p->name,name_cache[i].name,NAME_LEN); return; }
    char name[NAME_LEN]; memcpy(name,p->name,NAME_LEN); name[NAME_LEN-1]=0;
    size_t comm_len=strlen(name);
    const char *thread=strstr(name,"-MainThread");
    if(systemd_unit(p->pid,name,sizeof name)) {}
    else if(wsl&&p->pid!=1&&!strcmp(name,"init")) {
        /* WSL's /init personas (plan9, Relay, SessionLeader) share comm "init". */
        char path[48],argv0[64]; snprintf(path,sizeof path,"/proc/%u/cmdline",p->pid);
        if(read_small(path,argv0,sizeof argv0)>0) { argv0[strcspn(argv0,"(")]=0; char *b=strrchr(argv0,'/'); b=b?b+1:argv0; if(*b) { if(strlen(b)>sizeof name-5) b[sizeof name-5]=0; memcpy(name,"wsl:",4); memcpy(name+4,b,strlen(b)+1); } }
    }
    else if(comm_len==15||thread||isdigit((unsigned char)name[0])) {
        char exe[NAME_LEN]; if(exe_name(p->pid,exe,sizeof exe)) memcpy(name,exe,NAME_LEN);
        else if(thread) name[thread-name]=0;
    }
    user_suffix(p->pid,name,sizeof name);
    for(size_t i=0;name[i];i++) if((unsigned char)name[i]<32||name[i]==127) name[i]='?';
    memset(p->name,0,NAME_LEN); memcpy(p->name,name,strlen(name));
    Named *slot=&name_cache[name_next++%NAME_CACHE]; slot->pid=p->pid; slot->start=p->start; memcpy(slot->name,p->name,NAME_LEN);
}

static int detect_wsl(void) {
    char buf[256];
    if(read_small("/proc/sys/kernel/osrelease",buf,sizeof buf)<=0) return 0;
    for(char *c=buf;*c;c++) *c=(char)tolower((unsigned char)*c);
    return strstr(buf,"microsoft")!=NULL;
}
int platform_init(void) {
    hz=sysconf(_SC_CLK_TCK); pages=sysconf(_SC_PAGESIZE); if(hz<=0||pages<=0) return 1;
    self_uid=getuid(); wsl=detect_wsl(); read_topology(); return 0;
}
int platform_option(const char *arg) {
    if(!strcmp(arg,"--plain-names")) rich_names=0;
    else if(!strcmp(arg,"--wsl")) wsl=1;
    else if(!strcmp(arg,"--no-wsl")) wsl=0;
    else return 0;
    return 1;
}
const char *platform_usage(void) { return "[--plain-names] [--wsl|--no-wsl] "; }
const char *platform_describe(void) {
    return rich_names?(wsl?"service/exe names, WSL":"service/exe names"):(wsl?"comm names, WSL":"comm names");
}
void platform_reset(void) { prev.valid=0; }
/* SIOCOUTQ counts bytes sent but not yet acknowledged by the peer. */
int platform_unacked(int fd) { int queued=0; return ioctl(fd,SIOCOUTQ,&queued)<0?-1:queued; }
/* Tailscale/VPN addresses may appear after boot; bind before the interface is up. */
void platform_listener(int fd) { int yes=1; setsockopt(fd,IPPROTO_IP,IP_FREEBIND,&yes,sizeof yes); }

void platform_sample(Stats *s,double now) {
    double elapsed=now-prev.time; int ready=prev.valid&&elapsed>0; s->ready=ready;
    CpuTicks cpus[MAX_CORES+1]={{0}}; uint64_t user=0,sys=0;
    read_cpus(cpus,&s->cpu_slots,&s->cpu_count,&user,&sys);
    if(ready) {
        s->cpu_busy=cpu_busy(cpus[0],prev.cpus[0]);
        uint64_t d=delta(cpus[0].total,prev.cpus[0].total);
        if(d) { s->cpu_user=(uint32_t)(100000.0*delta(user,prev.user)/d); s->cpu_system=(uint32_t)(100000.0*delta(sys,prev.sys)/d); }
    }
    for(unsigned i=0;i<s->cpu_slots;i++) {
        s->cpu_percent[i]=ready&&prev.cpus[i+1].total?(uint16_t)(cpu_busy(cpus[i+1],prev.cpus[i+1])/10):0;
        s->cpu_class[i]=cpus[i+1].total?core_kind[i]:CORE_OFFLINE; /* offline hole */
    }
    s->p_cores=physical_cores[CORE_P]; s->e_cores=physical_cores[CORE_E];

    FILE *f=openfile("/proc/meminfo"); char line[256];
    if(f) { while(fgets(line,sizeof line,f)) {
        char key[64]; unsigned long long kb; if(sscanf(line,"%63s %llu",key,&kb)!=2) continue; uint64_t v=kb*1024;
        if(!strcmp(key,"MemTotal:")) s->mem_total=v; else if(!strcmp(key,"MemAvailable:")) s->mem_available=v;
        else if(!strcmp(key,"SwapTotal:")) s->swap_total=v; else if(!strcmp(key,"SwapFree:")) s->swap_free=v;
        else if(!strcmp(key,"MemFree:")) s->mem_free=v; else if(!strcmp(key,"Cached:")) s->mem_cached=v; else if(!strcmp(key,"Buffers:")) s->mem_buffers=v;
    } fclose(f); }

    uint64_t rx=0,tx=0,rd=0,wr=0; read_io(&rx,&tx,&rd,&wr);
    if(ready) {
        s->net_rx=(uint64_t)(delta(rx,prev.rx)/elapsed); s->net_tx=(uint64_t)(delta(tx,prev.tx)/elapsed);
        s->disk_read=(uint64_t)(delta(rd,prev.rd)/elapsed); s->disk_write=(uint64_t)(delta(wr,prev.wr)/elapsed);
    }
    static double fs_checked; static uint64_t fs_total,fs_avail;
    if(!fs_checked||now-fs_checked>=30) { struct statvfs fs; if(!statvfs("/",&fs)) { fs_total=(uint64_t)fs.f_blocks*fs.f_frsize; fs_avail=(uint64_t)fs.f_bavail*fs.f_frsize; } fs_checked=now; }
    s->fs_total=fs_total; s->fs_avail=fs_avail;
    double uptime=0; f=openfile("/proc/uptime"); if(f) { if(fscanf(f,"%lf",&uptime)!=1) uptime=0; fclose(f); } s->uptime=(uint64_t)uptime;

    ProcList *before=&lists[cur]; cur^=1; ProcList *list=&lists[cur]; list->count=0;
    read_processes(list); procs_finish(list,ready?before:NULL,elapsed);
    s->processes=(uint32_t)list->count;
    procs_top(list,s->top_cpu,s->top_rss);
    if(rich_names) for(int i=0;i<TOP_K;i++) { if(s->top_cpu[i]) display_name(s->top_cpu[i]); if(s->top_rss[i]) display_name(s->top_rss[i]); }

    memcpy(prev.cpus,cpus,sizeof cpus); prev.user=user; prev.sys=sys;
    prev.rx=rx; prev.tx=tx; prev.rd=rd; prev.wr=wr; prev.time=now; prev.valid=1;
}
