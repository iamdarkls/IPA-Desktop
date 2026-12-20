"""MSYS2 entry point; native process execution stays at the boundary."""
from pathlib import Path
import os
import re
import subprocess
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from device_tools.packaging import PackageBuilder


def inspect_dependencies(file):
    data = subprocess.check_output(['objdump', '-p', str(file)], text=True)
    return re.findall(r'DLL Name:\s*(\S+)', data)


def toolchain_bin():
    prefix = os.environ.get('MINGW_PREFIX')
    if not prefix:
        raise RuntimeError('MINGW_PREFIX is unset; run packaging from the active MSYS2 toolchain')
    return Path(subprocess.check_output(['cygpath', '-w', prefix], text=True).strip()) / 'bin'


def main():
    root = Path(__file__).resolve().parents[3]
    mingw = toolchain_bin()
    system = Path(os.environ['SYSTEMROOT']) / 'System32'
    count = PackageBuilder(root, mingw, system, inspect_dependencies).create()
    print(f'Packaged {count} Windows binaries and license notices')


if __name__ == '__main__':
    main()
