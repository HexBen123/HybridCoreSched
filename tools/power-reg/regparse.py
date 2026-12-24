# 读 .reg 文本：按项（[...]）收集取值行，原样保留取值文本；续行（行尾反斜杠）合并成一行
import re, sys, collections
def load(path, encoding='utf-8-sig'):
    text=open(path,encoding=encoding).read().replace('\r','')
    # join continuation lines
    text=re.sub(r'\\\n\s*','',text)
    keys=collections.OrderedDict(); cur=None
    for line in text.split('\n'):
        if line.startswith('['):
            cur=line[1:-1]; keys.setdefault(cur,collections.OrderedDict()); continue
        if cur is None or not line.strip() or line.startswith(';'): continue
        m=re.match(r'^(@|"(?:[^"\\]|\\.)*")=(.*)$',line)
        if not m: print('UNPARSED',repr(line[:80]),file=sys.stderr); continue
        name=m.group(1); val=m.group(2)
        keys[cur][name]=val
    return keys
def dec(v):
    if v.startswith('dword:'): return int(v[6:],16)
    if v.startswith('hex(2):') or v.startswith('hex(7):'):
        b=bytes(int(x,16) for x in v.split(':',1)[1].split(',') if x)
        return b.decode('utf-16le').rstrip('\x00')
    if v.startswith('hex:'):
        b=bytes(int(x,16) for x in v[4:].split(',') if x); return b
    if v.startswith('"'): return v[1:-1]
    return v
