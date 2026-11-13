import os, json, base64, subprocess, sys

# 读设备清单,解出 203.0.113.27 的口令(DPAPI,同一用户同一台机器才能解)。
import ctypes
from ctypes import wintypes

path = os.path.join(os.environ['APPDATA'], 'TalosDesk', 'devices.json')
data = json.load(open(path, encoding='utf-8-sig'))

if isinstance(data, dict):
    data = data.get('value', [])

class DATA_BLOB(ctypes.Structure):
    _fields_ = [('cbData', wintypes.DWORD), ('pbData', ctypes.POINTER(ctypes.c_char))]

def unprotect(b64):
    raw = base64.b64decode(b64)
    blob = DATA_BLOB()
    buf = ctypes.create_string_buffer(raw, len(raw))
    blob.cbData = len(raw)
    blob.pbData = ctypes.cast(buf, ctypes.POINTER(ctypes.c_char))
    out = DATA_BLOB()
    if not ctypes.windll.crypt32.CryptUnprotectData(ctypes.byref(blob), None, None, None, None, 0, ctypes.byref(out)):
        raise ctypes.WinError()
    try:
        return ctypes.string_at(out.pbData, out.cbData).decode('utf-8')
    finally:
        ctypes.windll.kernel32.LocalFree(out.pbData)

target = sys.argv[1] if len(sys.argv) > 1 else '203.0.113.27'
for d in data:
    if d.get('Host') == target:
        print('host   =', d.get('Host'), 'port =', d.get('Port'), 'user =', d.get('User'))
        c = d.get('PasswordCipher')
        if c:
            print('password =', unprotect(c))
        else:
            print('password = (not stored)')
        break
else:
    print('not found')
