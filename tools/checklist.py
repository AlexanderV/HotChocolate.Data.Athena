"""doc.py append <chunk.md>   -> appends the chunk to doc/usage.md
   doc.py tick ID [ID...]     -> marks checklist items as done"""
import io, os, re, sys

root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
cmd, args = sys.argv[1], sys.argv[2:]

if cmd == 'append':
    usage = os.path.join(root, 'doc', 'usage.md')
    chunk = io.open(args[0], encoding='utf-8').read()
    text = io.open(usage, encoding='utf-8').read().rstrip('\n') + '\n\n' + chunk.strip('\n') + '\n'
    io.open(usage, 'w', encoding='utf-8', newline='\n').write(text)
elif cmd == 'tick':
    path = os.path.join(root, 'doc', 'checklist.md')
    text = io.open(path, encoding='utf-8').read()
    for item in args:
        text, n = re.subn(r'- \[ \] \*\*%s\*\*' % re.escape(item), '- [x] **%s**' % item, text)
        assert n == 1, item
    io.open(path, 'w', encoding='utf-8', newline='\n').write(text)
    print(text.count('- [x]'), 'done,', text.count('- [ ]'), 'open')
