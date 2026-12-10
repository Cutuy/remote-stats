#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include "server.h"

uint64_t delta(uint64_t now, uint64_t before) { return now>=before?now-before:0; }
uint32_t cpu_busy(CpuTicks now, CpuTicks before) {
    uint64_t d=delta(now.total,before.total), idle=delta(now.idle,before.idle);
    return d?(uint32_t)(100000.0*(d-(idle>d?d:idle))/d):0;
}
double mono(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC,&t); return t.tv_sec+t.tv_nsec/1e9; }

Proc *proc_push(ProcList *l) {
    if(l->count==l->cap) {
        size_t cap=l->cap?l->cap*2:1024; Proc *buf=realloc(l->items,cap*sizeof *buf);
        if(!buf) { perror("process buffer"); exit(1); }
        l->items=buf; l->cap=cap;
    }
    Proc *p=&l->items[l->count++]; memset(p,0,sizeof *p); return p;
}
static int by_pid(const void *a,const void *b) { uint32_t x=((const Proc*)a)->pid,y=((const Proc*)b)->pid; return (x>y)-(x<y); }
void procs_finish(ProcList *now, const ProcList *before, double elapsed) {
    qsort(now->items,now->count,sizeof(Proc),by_pid);
    if(!before||!before->count||elapsed<=0) return;
    for(size_t i=0;i<now->count;i++) {
        Proc *p=&now->items[i]; const Proc *old=bsearch(p,before->items,before->count,sizeof(Proc),by_pid);
        /* PID and start time must both match: a reused PID starts at zero. */
        if(old&&old->start==p->start) p->cpu=(uint32_t)fmin(UINT32_MAX,100000.0*delta(p->cpu_ns,old->cpu_ns)/1e9/elapsed);
    }
}
static void insert_top(Proc **top,Proc *p,int cpu) {
    for(int i=0;i<TOP_K;i++) if(!top[i]||(cpu?p->cpu>top[i]->cpu:p->rss>top[i]->rss)) {
        for(int j=TOP_K-1;j>i;j--) top[j]=top[j-1];
        top[i]=p; break;
    }
}
void procs_top(ProcList *l, Proc *by_cpu[TOP_K], Proc *by_rss[TOP_K]) {
    for(int i=0;i<TOP_K;i++) by_cpu[i]=by_rss[i]=NULL;
    for(size_t i=0;i<l->count;i++) { insert_top(by_cpu,&l->items[i],1); insert_top(by_rss,&l->items[i],0); }
}
