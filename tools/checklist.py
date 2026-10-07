"""checklist.py tick ID [ID...]   -> marks checklist items as done, then prints the totals
   checklist.py tick              -> prints the totals only"""
import io, os, re, sys

root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
cmd, args = sys.argv[1], sys.argv[2:]

if cmd == 'tick':
    path = os.path.join(root, 'doc', 'checklist.md')
    text = io.open(path, encoding='utf-8').read()
    for item in args:
        text, n = re.subn(r'- \[ \] \*\*%s\*\*' % re.escape(item), '- [x] **%s**' % item, text)
        assert n == 1, item
    io.open(path, 'w', encoding='utf-8', newline='\n').write(text)
    print(text.count('- [x]'), 'done,', text.count('- [ ]'), 'open')
