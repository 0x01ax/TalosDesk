import io

p = "Chrome/SessionTree.cs"
s = io.open(p, encoding="utf-8").read()

n = s.count('FindResource("NavItem")')
s = s.replace('FindResource("NavItem")', 'FindResource("TreeItem")')

# The style now carries Height/Margin/Padding -- drop the per-row copies.
for h in (30, 28):
    old = (
        "            Height = %d,\n"
        "            Margin = new Thickness(4, 0, 4, 0),\n"
        "            Padding = new Thickness(0),\n" % h
    )
    s = s.replace(old, "")

io.open(p, "w", encoding="utf-8", newline="").write(s)
print("styles replaced:", n)
