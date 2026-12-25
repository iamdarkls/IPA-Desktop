"""Select the nearest earlier stable Desktop version, including during a rerun."""
import re
import sys
from desktop import version


def previous(tags, current):
    limit = tuple(map(int, current.split('.')))
    versions = (tuple(map(int, tag[1:].split('.'))) for tag in tags
                if re.fullmatch(r'v\d+\.\d+\.\d+', tag))
    candidate = max((v for v in versions if v < limit), default=None)
    if candidate is None:
        raise ValueError('No earlier Desktop release to test')
    return '.'.join(map(str, candidate))


if __name__ == '__main__':
    print(previous(sys.stdin.read().splitlines(), version()))
