import os
import re
import subprocess
import sys
from pathlib import Path


def projects(diff):
    touched = set()
    for entry in diff.splitlines():
        modes, name = entry.split('\t')
        if (modes.split()[:2] not in ([':100644', '100644'], [':000000', '100644']) or
                not re.fullmatch(r'src/Nethermind/[A-Za-z][\w.-]*/(?:[\w-][\w.-]*/)*[\w-][\w.-]*\.cs', name) or
                re.search(r'Generator|\.Analyzers|\.Fody|\.Build$', name.split('/')[2], re.I)):
            raise ValueError(f'Not a regular source or test file: {name}')
        touched.add(Path(name).parts[2])
    if not touched:
        raise ValueError('Empty patch')
    return sorted(touched)


def apply(sha):
    temp = Path(os.environ['RUNNER_TEMP'])
    subprocess.run(['git', 'fetch', '--depth=1', 'origin', sha], check=True)
    subprocess.run(['git', 'checkout', '--detach', sha], check=True)
    subprocess.run(['git', 'apply', '--index', temp / 'fix/fix.patch'], check=True)
    diff = subprocess.check_output(['git', 'diff', '--cached', '--raw', '--no-renames'], text=True)
    (temp / 'projects').write_text('\n'.join(projects(diff)) + '\n')


if __name__ == '__main__':
    apply(sys.argv[1])
