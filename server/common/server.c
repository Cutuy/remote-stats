/* Collector core shared by every OS: options, listeners, latest-wins delivery and the
 * explicit little-endian wire encoding (no ABI structs, pointers or padding). */
#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <math.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <time.h>
#include <unistd.h>
#include "server.h"

#ifndef MSG_NOSIGNAL
#define MSG_NOSIGNAL 0 /* SIGPIPE is ignored below */
#endif
enum { MAX_CLIENTS=8, MAX_LISTENERS=4 };
static uint64_t sequence;
static volatile sig_atomic_t running=1;
static void stop(int sig) { (void)sig; running=0; }
static void put16(uint8_t *b,int o,uint16_t n) { b[o]=n; b[o+1]=n>>8; }
static void put32(uint8_t *b,int o,uint32_t n) { for(int i=0;i<4;i++) b[o+i]=(uint8_t)(n>>(i*8)); }
static void put64(uint8_t *b,int o,uint64_t n) { for(int i=0;i<8;i++) b[o+i]=(uint8_t)(n>>(i*8)); }

static void collect(uint8_t *b,uint32_t interval) {
    double began=mono();
    Stats s; memset(&s,0,sizeof s);
    platform_sample(&s,began);
    memset(b,0,FRAME_SIZE); memcpy(b,"RST1",4); put16(b,4,2); put16(b,6,FRAME_SIZE);
    put64(b,8,++sequence);
    struct timespec wall; clock_gettime(CLOCK_REALTIME,&wall); put64(b,16,(uint64_t)wall.tv_sec*1000+wall.tv_nsec/1000000);
    put32(b,24,interval); put32(b,28,s.cpu_count); put32(b,32,s.cpu_busy); put32(b,36,s.processes);
    put64(b,40,s.mem_total); put64(b,48,s.mem_available); put64(b,56,s.swap_total); put64(b,64,s.swap_free);
    put64(b,72,s.net_rx); put64(b,80,s.net_tx); put64(b,88,s.disk_read); put64(b,96,s.disk_write);
    put64(b,104,s.fs_total); put64(b,112,s.fs_avail); put64(b,120,s.uptime);
    double load[3]={0}; getloadavg(load,3); for(int i=0;i<3;i++) put32(b,128+4*i,(uint32_t)(load[i]*1000));
    put32(b,140,s.ready?1:0); gethostname((char*)b+152,63); b[215]=0;
    unsigned slots=s.cpu_slots>MAX_CORES?MAX_CORES:s.cpu_slots; put32(b,344,slots);
    for(unsigned i=0;i<slots;i++) put16(b,216+2*i,(uint16_t)((s.cpu_percent[i]&0x3fff)|((s.cpu_class[i]&3)<<14)));
    put32(b,348,s.cpu_user); put32(b,352,s.cpu_system); put64(b,356,s.mem_free); put64(b,364,s.mem_cached); put64(b,372,s.mem_buffers);
    put16(b,380,s.p_cores); put16(b,382,s.e_cores);
    for(int i=0;i<2*TOP_K;i++) {
        const Proc *p=i<TOP_K?s.top_cpu[i]:s.top_rss[i-TOP_K]; if(!p) continue;
        int o=384+i*64; put32(b,o,p->pid); put32(b,o+4,p->cpu); put64(b,o+8,p->rss); put64(b,o+16,p->start);
        memcpy(b+o+24,p->name,NAME_LEN); b[o+63]=0;
    }
    put64(b,144,(uint64_t)((mono()-began)*1e6));
}

/* Mailbox per client: at most one frame queued in the kernel; a newer sample replaces an
   undelivered one instead of queuing behind it. The platform reports bytes not yet
   acknowledged, so a stalled path (sleep, Tailscale re-route, frozen reader) never builds a
   backlog of old frames. A client that stays stalled past the limit is dropped and reconnects. */
static int has_newer[MAX_CLIENTS];        /* the latest frame has not reached this client yet */
static double waiting_since[MAX_CLIENTS]; /* when it first had to wait; 0 while not waiting */
static void close_client(int *fd,int slot) { if(*fd>=0) close(*fd); *fd=-1; has_newer[slot]=0; waiting_since[slot]=0; }
static void deliver(int *fd,int slot,const uint8_t *b,double now,double stall_limit) {
    if(*fd<0||!has_newer[slot]) return;
    int queued=platform_unacked(*fd);
    if(queued<0) { close_client(fd,slot); return; }
    if(queued>0) {
        if(!waiting_since[slot]) waiting_since[slot]=now;
        else if(now-waiting_since[slot]>stall_limit) close_client(fd,slot);
        return;
    }
    /* An empty queue always fits one frame; a short write means a broken socket. */
    if(send(*fd,b,FRAME_SIZE,MSG_NOSIGNAL|MSG_DONTWAIT)!=FRAME_SIZE) { close_client(fd,slot); return; }
    has_newer[slot]=0; waiting_since[slot]=0;
}
static int nonblocking_cloexec(int fd) {
    int flags=fcntl(fd,F_GETFL);
    return flags<0||fcntl(fd,F_SETFL,flags|O_NONBLOCK)<0||fcntl(fd,F_SETFD,FD_CLOEXEC)<0?-1:0;
}

int main(int argc,char **argv) {
    int port=47391; uint32_t interval=2000; int once=0;
    const char *binds[MAX_LISTENERS]; int nbinds=0;
    if(platform_init()) return 1;
    for(int i=1;i<argc;i++) {
        if(!strcmp(argv[i],"--once")) once=1;
        else if(!strcmp(argv[i],"--port")&&i+1<argc) port=atoi(argv[++i]);
        else if(!strcmp(argv[i],"--interval-ms")&&i+1<argc) interval=(uint32_t)atoi(argv[++i]);
        else if(!strcmp(argv[i],"--bind")&&i+1<argc&&nbinds<MAX_LISTENERS) binds[nbinds++]=argv[++i];
        else if(platform_option(argv[i])) {}
        else { fprintf(stderr,"Usage: %s [--port 47391] [--interval-ms 2000] [--bind IPv4]... %s[--once]\n",argv[0],platform_usage()); return 2; }
    }
    if(port<1||port>65535||interval<500||interval>60000) { fprintf(stderr,"Invalid port or interval (500..60000ms)\n"); return 2; }
    if(!nbinds) binds[nbinds++]="127.0.0.1";
    signal(SIGINT,stop); signal(SIGTERM,stop); signal(SIGPIPE,SIG_IGN);
    uint8_t frame[FRAME_SIZE];
    if(once) {
        collect(frame,interval); struct timespec t={interval/1000,(interval%1000)*1000000}; nanosleep(&t,NULL); collect(frame,interval);
        return fwrite(frame,1,FRAME_SIZE,stdout)==FRAME_SIZE?0:1;
    }
    /* Listeners first, then client slots. Clients never send data; only EOF is read. */
    enum { CLIENT0=MAX_LISTENERS };
    struct pollfd fds[MAX_LISTENERS+MAX_CLIENTS]; int yes=1;
    for(int i=0;i<MAX_LISTENERS+MAX_CLIENTS;i++) fds[i]=(struct pollfd){-1,POLLIN,0};
    for(int i=0;i<nbinds;i++) {
        struct sockaddr_in addr={.sin_family=AF_INET,.sin_port=htons((uint16_t)port)};
        if(inet_pton(AF_INET,binds[i],&addr.sin_addr)!=1) { fprintf(stderr,"Invalid IPv4 bind address: %s\n",binds[i]); return 2; }
        int fd=socket(AF_INET,SOCK_STREAM,0);
        if(fd<0||nonblocking_cloexec(fd)) { perror("socket"); return 1; }
        setsockopt(fd,SOL_SOCKET,SO_REUSEADDR,&yes,sizeof yes);
        platform_listener(fd);
        if(bind(fd,(struct sockaddr*)&addr,sizeof addr)||listen(fd,8)) { fprintf(stderr,"listen %s:%d: %s\n",binds[i],port,strerror(errno)); return 1; }
        fds[i].fd=fd;
        fprintf(stderr,"remote-stats listening on %s:%d\n",binds[i],port);
    }
    fprintf(stderr,"remote-stats %ums, %d-byte frames, %s\n",interval,FRAME_SIZE,platform_describe());
    double next=0; int was_active=0;
    /* Undelivered frames are retried every 100 ms; stalled clients go after 3 intervals (min 10 s). */
    const double stall_limit=fmax(10,3*interval/1000.0);
    while(running) {
        int active=0; for(int i=CLIENT0;i<CLIENT0+MAX_CLIENTS;i++) if(fds[i].fd>=0) active++;
        if(!active&&was_active) { platform_reset(); was_active=0; next=0; }
        int timeout=active?(int)fmax(0,(next-mono())*1000):-1;
        int waiting=0; for(int i=0;i<MAX_CLIENTS;i++) if(fds[CLIENT0+i].fd>=0&&has_newer[i]) waiting=1;
        if(waiting&&(timeout<0||timeout>100)) timeout=100;
        int result=poll(fds,MAX_LISTENERS+MAX_CLIENTS,timeout); if(result<0) { if(errno==EINTR) continue; perror("poll"); break; }
        for(int l=0;l<nbinds;l++) if(fds[l].revents&POLLIN) {
            int fd; while((fd=accept(fds[l].fd,NULL,NULL))>=0) {
                if(nonblocking_cloexec(fd)) { close(fd); continue; }
                setsockopt(fd,IPPROTO_TCP,TCP_NODELAY,&yes,sizeof yes); int slot=-1;
                for(int i=CLIENT0;i<CLIENT0+MAX_CLIENTS;i++) if(fds[i].fd<0) { slot=i; break; }
                if(slot<0) { close(fd); continue; }
                /* A new client gets the current sample at once if one is being produced. */
                int c=slot-CLIENT0; fds[slot].fd=fd; fds[slot].revents=0; waiting_since[c]=0; has_newer[c]=active&&sequence;
                deliver(&fds[slot].fd,c,frame,mono(),stall_limit); active++;
            }
        }
        for(int i=CLIENT0;i<CLIENT0+MAX_CLIENTS;i++) if(fds[i].fd>=0&&fds[i].revents) {
            char c; ssize_t n=recv(fds[i].fd,&c,1,MSG_DONTWAIT);
            if(n==0||(n<0&&errno!=EAGAIN&&errno!=EWOULDBLOCK)||(fds[i].revents&(POLLHUP|POLLERR|POLLNVAL))) close_client(&fds[i].fd,i-CLIENT0);
        }
        if(active&&mono()>=next) {
            collect(frame,interval); double now=mono();
            for(int i=CLIENT0;i<CLIENT0+MAX_CLIENTS;i++) { has_newer[i-CLIENT0]=fds[i].fd>=0; deliver(&fds[i].fd,i-CLIENT0,frame,now,stall_limit); }
            next=mono()+interval/1000.0; was_active=1;
        } else if(waiting) {
            double now=mono(); for(int i=CLIENT0;i<CLIENT0+MAX_CLIENTS;i++) if(has_newer[i-CLIENT0]) deliver(&fds[i].fd,i-CLIENT0,frame,now,stall_limit);
        }
    }
    for(int i=0;i<MAX_LISTENERS+MAX_CLIENTS;i++) if(fds[i].fd>=0) close(fds[i].fd);
    return 0;
}
