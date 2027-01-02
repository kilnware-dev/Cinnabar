"""Real Windows Kate Run integration. --visible-run explicitly opens test consoles.

Only isolated temporary projects are used. The optional constant-return app
is an actual Run feature check, not a proof fixture or user program.
"""
import argparse
import ctypes
from ctypes import wintypes
import json
from pathlib import Path
import queue
import re
import subprocess
import sys
import tempfile
import threading
import time
import traceback

from smoke_windows import frame, read


# Direct input only to the exact console PID acknowledged by our Run bridge.
# This separate helper is launched without an existing console. It never uses
# keyboard focus, SendKeys, or any unrelated user window.
def acknowledge_console(pid,expected_text=None):
    kernel=ctypes.WinDLL('kernel32',use_last_error=True)
    kernel.FreeConsole() # a test helper may inherit an automation console
    kernel.AttachConsole.argtypes=[wintypes.DWORD]
    kernel.AttachConsole.restype=wintypes.BOOL
    if not kernel.AttachConsole(wintypes.DWORD(pid)):
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        pids=(wintypes.DWORD*64)()
        count=kernel.GetConsoleProcessList(pids,64)
        assert 0<count<=64 and pid in pids[:count], 'Not the acknowledged Run console'
        if expected_text is not None:
            # Read the actual retained visible output buffer, not bridge logs.
            class Coord(ctypes.Structure):
                _fields_=[('x',ctypes.c_short),('y',ctypes.c_short)]
            class Rect(ctypes.Structure):
                _fields_=[('left',ctypes.c_short),('top',ctypes.c_short),('right',ctypes.c_short),('bottom',ctypes.c_short)]
            class Info(ctypes.Structure):
                _fields_=[('size',Coord),('cursor',Coord),('attributes',wintypes.WORD),('window',Rect),('maximum',Coord)]
            kernel.CreateFileW.argtypes=[wintypes.LPCWSTR,wintypes.DWORD,wintypes.DWORD,ctypes.c_void_p,wintypes.DWORD,wintypes.DWORD,wintypes.HANDLE]
            kernel.CreateFileW.restype=wintypes.HANDLE
            kernel.CloseHandle.argtypes=[wintypes.HANDLE]
            screen=kernel.CreateFileW('CONOUT$',0x80000000,3,None,3,0,None)
            if screen==ctypes.c_void_p(-1).value:raise ctypes.WinError(ctypes.get_last_error())
            try:
                info=Info()
                kernel.GetConsoleScreenBufferInfo.argtypes=[wintypes.HANDLE,ctypes.POINTER(Info)]
                assert kernel.GetConsoleScreenBufferInfo(screen,ctypes.byref(info))
                kernel.ReadConsoleOutputCharacterW.argtypes=[wintypes.HANDLE,wintypes.LPWSTR,wintypes.DWORD,Coord,ctypes.POINTER(wintypes.DWORD)]
                count=info.size.x*(min(info.cursor.y+1,info.size.y))
                text=ctypes.create_unicode_buffer(count+1);read=wintypes.DWORD()
                assert kernel.ReadConsoleOutputCharacterW(screen,text,count,Coord(0,0),ctypes.byref(read))
                if any(part not in text.value for part in expected_text):raise AssertionError('Expected retained console text not visible yet')
            finally:kernel.CloseHandle(screen)
        class Key(ctypes.Structure):
            _fields_=[('down',wintypes.BOOL),('repeat',wintypes.WORD),('virtual',wintypes.WORD),
                      ('scan',wintypes.WORD),('character',wintypes.WCHAR),('state',wintypes.DWORD)]
        class Record(ctypes.Structure):
            _fields_=[('kind',wintypes.WORD),('key',Key)]
        kernel.CreateFileW.argtypes=[wintypes.LPCWSTR,wintypes.DWORD,wintypes.DWORD,ctypes.c_void_p,wintypes.DWORD,wintypes.DWORD,wintypes.HANDLE]
        kernel.CreateFileW.restype=wintypes.HANDLE
        kernel.WriteConsoleInputW.argtypes=[wintypes.HANDLE,ctypes.POINTER(Record),wintypes.DWORD,ctypes.POINTER(wintypes.DWORD)]
        kernel.CloseHandle.argtypes=[wintypes.HANDLE]
        handle=kernel.CreateFileW('CONIN$',0xc0000000,3,None,3,0,None)
        if handle==ctypes.c_void_p(-1).value:
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            records=(Record*2)(Record(1,Key(True,1,13,28,'\r',0)),Record(1,Key(False,1,13,28,'\r',0)))
            written=wintypes.DWORD()
            if not kernel.WriteConsoleInputW(handle,records,2,ctypes.byref(written)) or written.value!=2:
                raise ctypes.WinError(ctypes.get_last_error())
        finally:
            kernel.CloseHandle(handle)
    finally:
        kernel.FreeConsole()


class Workspace:
    def __init__(self,root,bridge,compiler,kind,manifest=None,source=None,files=None):
        self.root=root;self.bridge=bridge;self.compiler=compiler
        (root/'cinnabar.yaml').write_text(manifest or f'''version: "2026.12"
profiles:
  debug:
    optimization: O0
    proofs: true
targets:
  sample:
    type: {kind}
    entry: main.cb
''')
        self.doc=root/'main.cb';self.source=source or ('export fn sample(i32 value) -> i32 { return value; }\n' if kind=='interface' else self.app(7));self.doc.write_bytes((self.source.replace('\n','\r\n') if kind=='interface' else self.source).encode('utf-8'))
        for path,contents in (files or {}).items():(root/path).write_text(contents)
        self.log=(root/'bridge.log').open('w+',encoding='utf-8')
        self.process=subprocess.Popen([str(bridge),'--compiler',str(compiler)],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=self.log,cwd=root,creationflags=subprocess.CREATE_NO_WINDOW)
        self.messages=queue.Queue();self.events=[];self.version=1
        def pump():
            try:
                while True:
                    message=read(self.process.stdout)
                    if message is None:break
                    self.messages.put(message)
            except Exception as error:self.messages.put(error)
            finally:self.messages.put(None)
        threading.Thread(target=pump,daemon=True).start()
    @staticmethod
    def app(value):return f'fn main(i32 argc, char** argv) -> i32 {{ return {value}; }}\n'
    def notify(self,method,params=None,id_=None):
        m={'jsonrpc':'2.0','method':method,'params':params or {}}
        if id_ is not None:m['id']=id_
        self.process.stdin.write(frame(m));self.process.stdin.flush()
    def answer(self,id_):
        end=time.monotonic()+60
        while time.monotonic()<end:
            m=self.messages.get(timeout=max(.1,end-time.monotonic()));assert m is not None and not isinstance(m,Exception),m;self.events.append(m)
            if 'method' in m and 'id' in m:self.process.stdin.write(frame({'jsonrpc':'2.0','id':m['id'],'result':None}));self.process.stdin.flush()
            if m.get('id')==id_ and 'method' not in m:assert 'error' not in m,m;return m['result']
        raise TimeoutError('LSP request timed out')
    def initialize(self):
        self.notify('initialize',{'rootUri':self.root.as_uri(),'capabilities':{}},1);assert self.answer(1)['capabilities']['hoverProvider']
        self.notify('initialized');self.notify('textDocument/didOpen',{'textDocument':{'uri':self.doc.as_uri(),'languageId':'cinnabar','version':1,'text':self.source}})
        return self.barrier(2)
    def barrier(self,id_):self.notify('cinnabar/configurations',id_=id_);return self.answer(id_)
    def change(self,source,save,id_,crlf=False,incremental=None):
        self.version+=1;self.notify('textDocument/didChange',{'textDocument':{'uri':self.doc.as_uri(),'version':self.version},'contentChanges':incremental or [{'text':source}]})
        if save:
            self.doc.write_bytes((source.replace('\n','\r\n') if crlf else source).encode('utf-8'));self.notify('textDocument/didSave',{'textDocument':{'uri':self.doc.as_uri()}})
        return self.barrier(id_)
    def run_rejected(self,expected):
        result=subprocess.run([str(self.bridge),'--run',str(self.doc)],cwd=self.root,capture_output=True,text=True,timeout=60,creationflags=subprocess.CREATE_NO_WINDOW)
        combined=result.stdout+result.stderr
        assert result.returncode!=0 and expected.lower() in combined.lower() and 'console PID' not in combined,(result.returncode,combined)
        print('Rejected before console:',combined.strip(),flush=True)
    def run_visible(self,expected):
        tool=subprocess.Popen([str(self.bridge),'--run',str(self.doc)],cwd=self.root,stdout=subprocess.PIPE,stderr=subprocess.STDOUT,text=True,creationflags=subprocess.CREATE_NO_WINDOW)
        lines=queue.Queue();output=[]
        def pump():
            for line in tool.stdout:lines.put(line)
            lines.put(None)
        threading.Thread(target=pump,daemon=True).start()
        try:
            end=time.monotonic()+90;pid=None
            while time.monotonic()<end:
                line=lines.get(timeout=max(.1,end-time.monotonic()));assert line is not None,output;output.append(line)
                match=re.search(r'console PID (\d+)',line)
                if match:pid=int(match.group(1));break
            assert pid is not None,output
            print('Owned integration console PID',pid,flush=True)
            # The constant-return fixture has no input; after process creation
            # let the wrapper reach its ordinary press-key prompt. Then target
            # its exact dedicated console, not the current foreground window.
            time.sleep(.8)
            ack_log=self.root/'console-ack.log'
            helper=subprocess.run([sys.executable,str(Path(__file__).resolve()),'--acknowledge-console',str(pid),'--ack-log',str(ack_log)],timeout=10,creationflags=subprocess.CREATE_NO_WINDOW)
            if helper.returncode!=0 and tool.poll() is None:
                print(f'Awaiting targeted acknowledgement of owned wrapper PID {pid}: {ack_log.read_text() if ack_log.exists() else helper.returncode}',flush=True)
                code=tool.wait(timeout=60)
            else:
                code=tool.wait(timeout=20)
            while True:
                line=lines.get(timeout=5)
                if line is None:break
                output.append(line)
            assert code==expected and f'Console exited with code {expected}' in ''.join(output),(code,output)
            print('Actual native console Run PASS:',expected,'wrapper PID',pid,flush=True)
        finally:
            if tool.poll() is None:tool.terminate();tool.wait(timeout=5)
    def close(self):
        try:
            self.notify('shutdown',{},99);self.answer(99);self.notify('exit');self.process.stdin.close();assert self.process.wait(timeout=15)==0
        finally:
            if self.process.poll() is None:
                try:self.process.stdin.close()
                except Exception:pass
                try:self.process.wait(timeout=10)
                except subprocess.TimeoutExpired:self.process.terminate();self.process.wait(timeout=5)
            self.log.close()


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('bridge',type=Path,nargs='?');parser.add_argument('compiler',type=Path,nargs='?')
    parser.add_argument('--expect-console-text',action='append');parser.add_argument('--visible-run',action='store_true');parser.add_argument('--acknowledge-console',type=int);parser.add_argument('--ack-log',type=Path)
    args=parser.parse_args()
    if sys.platform!='win32':parser.error('Windows is required')
    if args.acknowledge_console is not None:
        assert args.ack_log is not None
        try:
            end=time.monotonic()+8
            while True:
                try:acknowledge_console(args.acknowledge_console,args.expect_console_text);break
                except AssertionError:
                    if time.monotonic()>=end:raise
                    time.sleep(.15)
            args.ack_log.write_text('acknowledged exact owned console')
        except Exception:args.ack_log.write_text(traceback.format_exc());raise
        return
    bridge=args.bridge.resolve(strict=True);compiler=args.compiler.resolve(strict=True)
    with tempfile.TemporaryDirectory(prefix='cinnabar-kate-run-interface-') as name:
        w=Workspace(Path(name),bridge,compiler,'interface')
        try:w.initialize();w.run_rejected('runnable');assert not list(w.root.rglob('*.exe'))
        finally:w.close()
    if not args.visible_run:return
    with tempfile.TemporaryDirectory(prefix='cinnabar-kate-run-executable-',ignore_cleanup_errors=True) as name:
        w=Workspace(Path(name),bridge,compiler,'executable')
        try:
            config=w.initialize();assert config['launchCurrentSource'] and config['launchRequiresLease']
            artifact=Path(config['launchArtifact']);w.run_visible(7)
            original=artifact.read_bytes();mtime=artifact.stat().st_mtime_ns
            w.change(w.app(9),False,3);w.run_rejected('save');assert artifact.read_bytes()==original and artifact.stat().st_mtime_ns==mtime
            w.change(w.app('+'),True,4,crlf=True);w.run_rejected('CAT1001');assert artifact.read_bytes()==original and artifact.stat().st_mtime_ns==mtime
            # Saved CRLF bytes are equivalent to the LF editor buffer, not dirty.
            valid='fn main(i32 argc, char** argv) -> i32 { /* \U0001f600 */ return 9; }\n'
            w.change(valid,True,5,crlf=True);w.run_visible(9)
            last=artifact.read_bytes();last_time=artifact.stat().st_mtime_ns
            offset=len(valid[:valid.index('9;')].encode('utf-16-le'))//2
            changed=valid.replace('9;','11;')
            edit={'range':{'start':{'line':0,'character':offset},'end':{'line':0,'character':offset+1}},'text':'11'}
            w.change(changed,False,6,incremental=[edit]);w.run_rejected('save');assert artifact.read_bytes()==last and artifact.stat().st_mtime_ns==last_time
            w.change(changed,False,7,incremental=[{'range':{'start':{'line':999,'character':0},'end':{'line':999,'character':0}},'text':'x'}]);w.run_rejected('uncertain');assert artifact.read_bytes()==last
            print('PASS LF/CRLF current-source Runs, UTF-16 dirty/invalid/uncertain refusal, unchanged old image, release and recovery')
        finally:w.close()


if __name__=='__main__': main()
