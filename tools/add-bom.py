import pathlib, sys

p = pathlib.Path(sys.argv[1])
text = p.read_text(encoding="utf-8-sig")
# The Write tool may already emit a BOM, so utf-8-sig only strips the first one.
while text.startswith("\ufeff"):
    text = text[1:]
p.write_text(text, encoding="utf-8-sig")
print("bom ok", p)
