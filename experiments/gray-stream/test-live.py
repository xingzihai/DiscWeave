"""Cross-check the production C code with test-only optical I/O faults."""
import json, tempfile, subprocess, sys, os
from pathlib import Path
here=Path(__file__).resolve().parent
sys.path.insert(0,str(here.parent/'disc-repair'))
from format_v1 import Disc, GROUPS, LENGTH, BLOCK
if not __debug__: raise SystemExit('Run without -O')
image,orig,table=map(Path,sys.argv[1:])
with Disc(image) as media:
    layout,_,_=media.open_protected()
plan=layout.plan
CHUNK=262144

def at(col,cell=3,group=16):
    pos=(col*GROUPS+group)*BLOCK+cell*2048
    return layout.positions(pos,pos+8)[0]

def check(name,errors,offset=16*BLOCK,changes=(),ok=True,repeat=False,pattern=b'DISLIVE recovered'):
    req=[(offset,min(CHUNK,LENGTH-offset))]
    if repeat: req+=[(offset+128*CHUNK,4096),req[0]]
    env=dict(os.environ,DIS_TEST_LBA=''.join('E%d,'%x for x in errors)+''.join('X%d,'%x for x in changes))
    call=subprocess.run([reader,image,table],env=env,capture_output=True,
                input=''.join('%d %d\n'%row for row in req).encode(),timeout=60)
    diag=call.stderr
    if ok:
        with orig.open('rb') as f:
            expected=bytearray()
            for a,b in req:
                f.seek(a)
                expected+=f.read(b)
        assert call.returncode==0 and call.stdout==expected,(name,diag[-1000:])
        if repeat:assert diag.count(b'DISLIVE verified chunk=')==1
    else: assert call.returncode!=0 and not call.stdout,(name,diag[-1000:])
    assert pattern in diag,(name,diag[-1000:])
    print(json.dumps(dict(test=name,eio=errors,silent=changes,bytes=len(call.stdout),
         expected='match' if ok else 'refuse',events=[l for l in diag.decode().splitlines()
         if l.startswith('DISLIVE') and 'unreadable' not in l])),flush=True)

with tempfile.TemporaryDirectory() as td:
    reader=Path(td)/'read-test'
    subprocess.run(['cc','-std=gnu11','-Wall','-Wextra','-Werror','-O2',here/'gray-stream.c',
                    here/'fault-test.c','-Wl,--wrap=pread64','-o',reader,'-lcrypto','-lz'],check=True)
    check("5 data losses + cache eviction", [at(i) for i in range(5)],repeat=True)
    check("data & parity + backup index, map and table",
          [816,plan['anchors'][1]+15,plan['tables'][0][0][0],at(0),at(2),at(19),at(100),at(104)],
          pattern=b"using block table=1")
    check("same group six disjoint cells",[at(i,i*4) for i in range(6)])
    check("same group six overlapping",[at(i) for i in range(6)],ok=False,pattern=b"beyond budget")
    check("silent corruption with no I/O error",[],changes=[at(0)])
    check("silent corruption plus I/O error in one block",[at(0)],changes=[at(0,23)])
    check("backup unavailable and primary lost",[816,plan['index'][0][0]],ok=False,pattern=b'check')
    check("both maps lost",[at(0)]+[x+15 for x in plan['anchors']],ok=False,pattern=b'invalid Ubuntu')
    check("both tables lost",[at(0)]+[t[0][0] for t in plan['tables']],ok=False,pattern=b'both block tables')
    check("last sector read error",[layout.positions(LENGTH-2048,LENGTH)[0]],(LENGTH//CHUNK)*CHUNK,
          pattern=b'DISLIVE verified chunk=')
    check("short final chunk",[],(LENGTH//CHUNK)*CHUNK,changes=[layout.positions(LENGTH-2048,LENGTH)[0]])
    def pos(k):
        off=k*CHUNK+BLOCK+3*2048
        return layout.positions(off,off+8)[0]
    check("first chunk & installation LBAs",[pos(0),pos(7200)],0,changes=[845])
    check("installation read error",[pos(7200)],7200*CHUNK)
    check("installation silent change",[],9200*CHUNK,changes=[pos(9200)])
    print("PASS")
