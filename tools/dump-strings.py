"""Dump the user-visible strings of the Vault pages (for UIA markers)."""
import io
import re
import sys

for f in sys.argv[1:]:
    s = io.open(f, encoding="utf-8").read()
    print("==", f)
    seen = []
    for m in re.findall(r'Text\s*=\s*"([^"]+)"', s):
        if m not in seen:
            seen.append(m)
    for m in seen[:20]:
        codes = " ".join("U+%04X" % ord(c) for c in m)
        print("   %-16s %s" % (m, codes))
