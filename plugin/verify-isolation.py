#!/usr/bin/env python3
"""Fail closed unless current-kernel netlink reports an isolated lab namespace."""
import json
import subprocess
import sys


def isolated(links, default4, default6):
    return (isinstance(links, list) and len(links) == 1
            and links[0].get('ifname') == 'lo'
            and {'LOOPBACK', 'UP'}.issubset(links[0].get('flags', []))
            and not default4.strip() and not default6.strip())


def main():
    try:
        links = json.loads(subprocess.check_output(['ip', '-j', 'link', 'show'], text=True))
        default4 = subprocess.check_output(['ip', '-4', 'route', 'show', 'default'], text=True)
        default6 = subprocess.check_output(['ip', '-6', 'route', 'show', 'default'], text=True)
        if isolated(links, default4, default6):
            print('PASS: current network namespace has only loopback, no default routes')
            return 0
    except (OSError, subprocess.CalledProcessError, ValueError, TypeError, AttributeError):
        pass
    print('Refusing non-isolated or unverifiable network namespace', file=sys.stderr)
    return 2


if __name__ == '__main__':
    sys.exit(main())
