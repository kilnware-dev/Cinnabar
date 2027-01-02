"""Actual Windows Kate bridge LSP verification; no test program emitted or run."""
import argparse
import json
from pathlib import Path
import queue
import subprocess
import sys
import tempfile
import threading
import time


def frame(message):
    body=json.dumps(message,ensure_ascii=False).encode('utf-8')
    return f'Content-Length: {len(body)}\r\n\r\n'.encode('ascii')+body


def read(stream):
    headers={}
    while True:
        line=stream.readline()
        if not line:
            return None
        if line in (b'\r\n',b'\n'):
            break
        key,value=line.split(b':',1)
        headers[key.lower()]=value.strip()
    count=int(headers[b'content-length'])
    body=stream.read(count)
    if len(body)!=count:
        raise RuntimeError('Truncated LSP frame')
    return json.loads(body)


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('bridge',type=Path)
    parser.add_argument('compiler',type=Path)
    args=parser.parse_args()
    if sys.platform!='win32':
        parser.error('Windows is required; no mock compiler substitutes for this smoke')
    bridge=args.bridge.resolve(strict=True)
    compiler=args.compiler.resolve(strict=True)
    with tempfile.TemporaryDirectory(prefix='cinnabar-kate-windows-lsp-') as name:
        root=Path(name)
        (root/'cinnabar.yaml').write_text('''version: "2026.12"
profiles:
  debug:
    optimization: O0
    proofs: true
targets:
  sample:
    type: interface
    entry: main.cb
''')
        doc=root/'main.cb'
        source='export fn sample(i32 value) -> i32 { return value; }\n'
        doc.write_text(source)
        with (root/'bridge.log').open('w+',encoding='utf-8') as log:
            process=subprocess.Popen([str(bridge),'--compiler',str(compiler)],
                stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=log,cwd=root,
                creationflags=subprocess.CREATE_NO_WINDOW)
            messages=queue.Queue()
            events=[]
            def reader():
                try:
                    while True:
                        message=read(process.stdout)
                        if message is None:
                            break
                        messages.put(message)
                except Exception as error:
                    messages.put(error)
                finally:
                    messages.put(None)
            threading.Thread(target=reader,daemon=True).start()
            def send(method,params=None,id_=None):
                message={'jsonrpc':'2.0','method':method,'params':params or {}}
                if id_ is not None:
                    message['id']=id_
                process.stdin.write(frame(message))
                process.stdin.flush()
            def await_message(predicate,timeout=30):
                deadline=time.monotonic()+timeout
                while time.monotonic()<deadline:
                    message=messages.get(timeout=max(0.1,deadline-time.monotonic()))
                    if message is None or isinstance(message,Exception):
                        raise RuntimeError(f'Bridge ended: {message}')
                    if 'method' in message and 'id' in message:
                        process.stdin.write(frame({'jsonrpc':'2.0','id':message['id'],'result':None}))
                        process.stdin.flush()
                    events.append(message)
                    if predicate(message):
                        return message
                raise TimeoutError('LSP response timeout')
            try:
                send('initialize',{'rootUri':root.as_uri(),'workspaceFolders':[{'uri':root.as_uri(),'name':'sample'}],'capabilities':{}},1)
                init=await_message(lambda m:m.get('id')==1 and 'method' not in m)
                assert init['result']['capabilities']['hoverProvider'] is True,init
                send('initialized')
                send('textDocument/didOpen',{'textDocument':{'uri':doc.as_uri(),'languageId':'cinnabar','version':1,'text':source}})
                send('textDocument/hover',{'textDocument':{'uri':doc.as_uri()},'position':{'line':0,'character':source.index('value')+1}},2)
                hover=await_message(lambda m:m.get('id')==2 and 'method' not in m)
                assert 'i32 value' in hover['result']['contents']['value'],hover
                invalid='export fn sample(i32 value) -> i32 { return +; }\n'
                send('textDocument/didChange',{'textDocument':{'uri':doc.as_uri(),'version':2},'contentChanges':[{'text':invalid}]})
                diagnostic=await_message(lambda m:m.get('method')=='textDocument/publishDiagnostics' and
                    m.get('params',{}).get('uri')==doc.as_uri() and m['params'].get('version')==2 and
                    any(d.get('code')=='CAT1001' for d in m['params'].get('diagnostics',[])))
                assert diagnostic['params']['diagnostics'][0]['range']['start']['line']==0,diagnostic
                send('shutdown',{},3)
                await_message(lambda m:m.get('id')==3 and 'method' not in m)
                send('exit')
                process.stdin.close()
                assert process.wait(timeout=15)==0
                assert not list(root.rglob('*.exe')), 'Unexpected test executable'
                print('PASS Windows bridge: actual hover, unsaved CAT1001, clean shutdown, no test executable')
            except Exception:
                log.flush()
                log.seek(0)
                print('Bridge log:',log.read(),flush=True)
                print('Recent messages:',events[-10:],flush=True)
                raise
            finally:
                if process.poll() is None:
                    try:
                        process.stdin.close()
                    except Exception:
                        pass
                    try:
                        process.wait(timeout=10)
                    except subprocess.TimeoutExpired:
                        process.terminate()
                        process.wait(timeout=5)


if __name__=='__main__':
    main()
