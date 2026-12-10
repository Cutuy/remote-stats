"""Collector integration tests on the host OS (Linux or macOS): real metrics, bounded streams,
reconnect, load accuracy. OS-specific checks are skipped elsewhere."""
import os
from pathlib import Path
import signal
import socket
import struct
import subprocess
import sys
import time
import unittest

ROOT = Path(__file__).resolve().parents[1]
LINUX = sys.platform.startswith('linux')
SIZE = 1024

def frame(sock):
    data = bytearray()
    while len(data) < SIZE:
        chunk = sock.recv(SIZE-len(data))
        if not chunk:
            raise EOFError('truncated frame')
        data.extend(chunk)
    return bytes(data)

def u32(b, offset): return struct.unpack_from('<I', b, offset)[0]
def u64(b, offset): return struct.unpack_from('<Q', b, offset)[0]

def cpu_seconds(pid):
    if LINUX:
        fields=Path(f'/proc/{pid}/stat').read_text().rsplit(')',1)[1].split()
        return (int(fields[11])+int(fields[12]))/os.sysconf('SC_CLK_TCK')
    out=subprocess.run(['ps','-o','time=','-p',str(pid)],capture_output=True,text=True,check=True).stdout.strip()
    minutes,seconds=out.split(':')[-2:]
    return int(minutes)*60+float(seconds)

linux_only=unittest.skipUnless(LINUX,'Linux-specific')
# macOS keeps growing a paused loopback reader's receive buffer (SO_RCVBUF is not a cap),
# so the reader never pushes back and the collector's queue stays empty: nothing to test.
needs_bounded_reader=unittest.skipUnless(LINUX,'macOS auto-tunes the paused reader buffer')

@unittest.skipUnless(LINUX or sys.platform=='darwin', 'requires Linux or macOS')
class CollectorTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        subprocess.run(['make', 'server'], cwd=ROOT, check=True)
        with socket.socket() as s:
            s.bind(('127.0.0.1', 0))
            cls.port = s.getsockname()[1]
        cls.server = subprocess.Popen([str(ROOT/'bin/remote-stats-server'), '--port', str(cls.port), '--interval-ms', '500'], stderr=subprocess.DEVNULL)
        for _ in range(100):
            try:
                s=socket.create_connection(('127.0.0.1', cls.port), timeout=.1)
                s.close()
                break
            except OSError:
                time.sleep(.01)
        else:
            raise RuntimeError('collector did not start')

    @classmethod
    def tearDownClass(cls):
        cls.server.terminate()
        cls.server.wait(timeout=3)

    def connect(self):
        s=socket.create_connection(('127.0.0.1', self.port), timeout=3)
        s.settimeout(3)
        return s

    def test_frame_metrics_and_sorted_top_lists(self):
        with self.connect() as s:
            b=frame(s)
            while not u32(b,140)&1: b=frame(s)
            self.assertEqual(b[:4], b'RST1')
            self.assertEqual(struct.unpack_from('<HH',b,4),(2,SIZE))
            self.assertLessEqual(u32(b,32),100000)
            self.assertGreater(u32(b,28),0)
            self.assertGreater(u64(b,40),0)
            self.assertLessEqual(u64(b,48),u64(b,40))
            self.assertLessEqual(u32(b,344),64)
            self.assertLess(u64(b,144),500000)
            cpus=[u32(b,384+i*64+4) for i in range(5)]
            mem=[u64(b,704+i*64+8) for i in range(5)]
            self.assertEqual(cpus,sorted(cpus,reverse=True))
            self.assertEqual(mem,sorted(mem,reverse=True))
            self.assertGreater(mem[0],0)
            second=frame(s)
            self.assertGreater(u64(second,8),u64(b,8))
            self.assertGreater(u64(second,16),u64(b,16))

    @linux_only
    def test_kernel_hybrid_topology(self):
        expected={}
        for pmu,kind in [('cpu_core',1),('cpu_atom',2)]:
            path=Path('/sys/bus/event_source/devices')/pmu/'cpus'
            if not path.exists(): continue
            for item in path.read_text().strip().split(','):
                ends=item.split('-');first=int(ends[0]);last=int(ends[-1])
                for cpu in range(first,last+1): expected[cpu]=kind
        physical={1:set(),2:set()}
        with self.connect() as sock:
            b=frame(sock)
        for cpu in range(u32(b,344)):
            raw=struct.unpack_from('<H',b,216+2*cpu)[0]
            kind=raw>>14
            self.assertLessEqual(raw&0x3fff,10000)
            if kind==3: continue  # Offline CPU ID, not a real zero-usage core.
            self.assertEqual(kind,expected.get(cpu,0))
            if kind in physical:
                topology=Path(f'/sys/devices/system/cpu/cpu{cpu}/topology')
                physical[kind].add(((topology/'physical_package_id').read_text().strip(),(topology/'core_id').read_text().strip()))
        self.assertEqual(struct.unpack_from('<HH',b,380),(len(physical[1]),len(physical[2])))

    @unittest.skipUnless(sys.platform=='darwin','macOS-specific')
    def test_apple_perf_levels(self):
        def sysctl(name):
            r=subprocess.run(['sysctl','-n',name],capture_output=True,text=True)
            return int(r.stdout) if r.returncode==0 and r.stdout.strip() else None
        with self.connect() as sock:
            b=frame(sock)
        kinds=[struct.unpack_from('<H',b,216+2*i)[0]>>14 for i in range(u32(b,344))]
        self.assertEqual(len(kinds),u32(b,28))
        if sysctl('hw.nperflevels')!=2:
            self.assertEqual(set(kinds),{0}); return
        self.assertEqual(kinds.count(1),sysctl('hw.perflevel0.logicalcpu'))
        self.assertEqual(kinds.count(2),sysctl('hw.perflevel1.logicalcpu'))
        self.assertEqual(struct.unpack_from('<HH',b,380),(sysctl('hw.perflevel0.physicalcpu'),sysctl('hw.perflevel1.physicalcpu')))

    def test_cpu_load_is_one_core_percent(self):
        busy=subprocess.Popen([sys.executable,'-c','while True: pass'])
        try:
            with self.connect() as s:
                found=[]
                for _ in range(7):
                    b=frame(s)
                    for i in range(5):
                        o=384+i*64
                        if u32(b,o)==busy.pid: found.append(u32(b,o+4)/1000)
                self.assertTrue(found, 'busy process should appear in top five')
                self.assertGreater(max(found),40, 'busy process should use a substantial fraction of one CPU')
                self.assertLess(max(found),150)
        finally:
            busy.terminate();busy.wait(timeout=3)

    def test_multiple_clients_share_samples_and_reconnect(self):
        with self.connect() as a, self.connect() as b:
            fa=frame(a);fb=frame(b)
            # New clients may receive a cached frame; match streams by sequence.
            while u64(fa,8)<u64(fb,8): fa=frame(a)
            while u64(fb,8)<u64(fa,8): fb=frame(b)
            self.assertEqual(fa,fb)
        time.sleep(.15)
        with self.connect() as s:
            self.assertEqual(len(frame(s)),SIZE)

    def slow_reader(self):
        # Tiny receive window: frames the client has not read stay unacknowledged on the server.
        s=socket.socket();s.setsockopt(socket.SOL_SOCKET,socket.SO_RCVBUF,1024)
        s.settimeout(3);s.connect(('127.0.0.1',self.port))
        return s

    @needs_bounded_reader
    def test_paused_reader_gets_latest_not_backlog(self):
        with self.slow_reader() as s:
            frame(s);time.sleep(3)  # six intervals without reading
            stale=0
            while time.time()*1000-u64(frame(s),16)>400: stale+=1
            # Only what already sat in the client's own receive buffer; the old collector queued all six.
            self.assertLessEqual(stale,2)

    @needs_bounded_reader
    def test_stalled_reader_is_dropped(self):
        with self.slow_reader() as s:
            frame(s);time.sleep(12)  # stall limit is 10 s at a 500 ms interval
            with self.assertRaises((EOFError,ConnectionResetError)):
                for _ in range(20): frame(s)

    def test_no_clients_no_sampling(self):
        time.sleep(.7)  # Let the final client disconnect be observed.
        before=cpu_seconds(self.server.pid);time.sleep(1.2)
        self.assertLessEqual(cpu_seconds(self.server.pid)-before,0.01)

    @linux_only
    def test_truncated_comm_uses_executable_name(self):
        # comm keeps 15 bytes; the published name should be the full executable basename.
        import shutil, tempfile
        tmp=tempfile.mkdtemp()
        try:
            src=Path(tmp)/'spin.c';src.write_text('int main(void){for(volatile unsigned long i=0;;i++);}')
            exe=Path(tmp)/'remote-stats-long-spinner'
            subprocess.run(['cc','-O0',str(src),'-o',str(exe)],check=True)
            busy=subprocess.Popen([str(exe)])
            try:
                with self.connect() as s:
                    names=set()
                    for _ in range(7):
                        b=frame(s)
                        for i in range(5):
                            o=384+i*64
                            if u32(b,o)==busy.pid: names.add(b[o+24:o+64].split(b'\0')[0].decode())
                    # Under a systemd service (e.g. a CI runner agent), the service name wins by design.
                    units=[c for line in Path('/proc/self/cgroup').read_text().splitlines() if line.startswith('0::')
                           for c in line[3:].split('/') if c.endswith('.service') and not c.startswith('user@')]
                    expected=units[-1][:-len('.service')] if units else 'remote-stats-long-spinner'
                    self.assertIn(expected,names)
            finally:
                busy.terminate();busy.wait(timeout=3)
        finally:
            shutil.rmtree(tmp)

    @linux_only  # macOS has no 127.0.0.2 without an alias
    def test_extra_bind_address(self):
        # Two listeners (loopback twice-over via 127.0.0.2) serve the same frames.
        with socket.socket() as probe:
            probe.bind(('127.0.0.1',0));port=probe.getsockname()[1]
        server=subprocess.Popen([str(ROOT/'bin/remote-stats-server'),'--port',str(port),'--interval-ms','500','--bind','127.0.0.1','--bind','127.0.0.2'],stderr=subprocess.DEVNULL)
        try:
            for host in ('127.0.0.1','127.0.0.2'):
                for _ in range(100):
                    try: s=socket.create_connection((host,port),timeout=.2);break
                    except OSError: time.sleep(.02)
                else: self.fail(f'no listener on {host}')
                with s:
                    s.settimeout(3);self.assertEqual(frame(s)[:4],b'RST1')
        finally:
            server.terminate();server.wait(timeout=3)

    def test_invalid_arguments_rejected(self):
        for args in (['--interval-ms','0'], ['--port','99999'], ['--unknown'], ['--bind','not-an-ip']):
            p=subprocess.run([str(ROOT/'bin/remote-stats-server'),*args],capture_output=True)
            self.assertEqual(p.returncode,2)

if __name__=='__main__': unittest.main()
