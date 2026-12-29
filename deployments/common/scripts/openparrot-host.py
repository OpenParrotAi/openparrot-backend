#!/usr/bin/env python3
"""Install and operate the opt-in systemd bootstrap; never execute dotenv as code."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import pwd
import re
import selectors
import signal
import stat
import subprocess
import sys
import tempfile
import time

CONFIG = Path('/etc/openparrot/host.json')
PROGRAM = Path('/usr/local/libexec/openparrot/openparrot-host.py')
SCENARIOS = ('source', 'local-images', 'home', 'cloud-cloudflare', 'cloud-namecheap')
RUNUSER = '/usr/sbin/runuser' if Path('/usr/sbin/runuser').exists() else '/usr/bin/runuser'


def fail(message):
    raise ValueError(message)


def environment(user=None):
    account = pwd.getpwnam(user) if user else pwd.getpwuid(os.getuid())
    return {'PATH': '/usr/local/bin:/usr/bin:/bin', 'HOME': account.pw_dir,
            'USER': account.pw_name, 'LOGNAME': account.pw_name, 'LANG': 'C.UTF-8',
            'XDG_RUNTIME_DIR': f'/run/user/{account.pw_uid}',
            'DBUS_SESSION_BUS_ADDRESS': f'unix:path=/run/user/{account.pw_uid}/bus'}


def capture(command, *, env=None, timeout=5, limit=65536):
    """Bound time and both pipes, including descendants retaining a pipe."""
    process = subprocess.Popen(command, env=env or environment(), stdout=subprocess.PIPE,
                               stderr=subprocess.PIPE, start_new_session=True)
    output = bytearray()
    size = 0
    deadline = time.monotonic() + timeout
    try:
        with selectors.DefaultSelector() as selector:
            selector.register(process.stdout, selectors.EVENT_READ)
            selector.register(process.stderr, selectors.EVENT_READ)
            while selector.get_map():
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise TimeoutError('diagnostic timed out')
                for key, _ in selector.select(min(remaining, 0.2)):
                    block = os.read(key.fileobj.fileno(), 8192)
                    if not block:
                        selector.unregister(key.fileobj)
                        continue
                    size += len(block)
                    if size > limit:
                        raise ValueError('diagnostic output exceeded its limit')
                    if key.fileobj is process.stdout:
                        output.extend(block)
        code = process.wait(timeout=max(0.01, deadline - time.monotonic()))
        if code:
            raise ValueError('command failed; inspect the service journal')
        return output.decode('utf-8')
    finally:
        try:
            os.killpg(process.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        process.wait()
        process.stdout.close()
        process.stderr.close()


def compose_command(config):
    root = Path(config['root'])
    scenario = config['scenario']
    command = ['/usr/bin/docker', '--host', 'unix:///var/run/docker.sock', 'compose']
    if scenario == 'source':
        return command + ['--env-file', str(root / 'docker/.env.local'),
                          '-f', str(root / 'docker/compose.local-source.yml')]
    deployments = root
    command += ['--project-directory', str(deployments / scenario),
                '--project-name', 'openparrot-' + scenario,
                '--env-file', str(deployments / scenario / '.env')]
    if scenario != 'local-images':
        command += ['-f', str(deployments / 'common/compose/secure.yml')]
    return command + ['-f', str(deployments / scenario / 'compose.yml')]


def as_operator(config, command):
    return [RUNUSER, '-u', config['operator'], '--'] + command


def render_config(root, operator, scenario):
    config = {'root': str(Path(root).resolve(strict=True)), 'operator': operator, 'scenario': scenario}
    account = pwd.getpwnam(operator)
    if account.pw_uid in (0, 10001, 10002):
        fail('use the regular Compose operator, not root or a service account')
    command = compose_command(config)
    # Compose resolves dotenv/interpolation as the operator; nothing is sourced as root.
    capture(as_operator(config, command + ['config', '--quiet']),
            env=environment(operator), timeout=30, limit=4 * 1024 * 1024)
    return config


def atomic_write(path, content, mode=0o644):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    if path.is_symlink():
        fail('refusing to overwrite a symbolic link: ' + str(path))
    if path.exists() and path.read_text() == content:
        return
    descriptor, temporary = tempfile.mkstemp(prefix='.' + path.name, dir=path.parent)
    try:
        with os.fdopen(descriptor, 'w') as output:
            output.write(content)
            os.fchmod(output.fileno(), mode)
        os.replace(temporary, path)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def install_file(path, content, mode=0o644):
    """Privileged installation must not traverse operator-controlled directories."""
    path = Path(path)
    for directory in reversed(path.parents):
        if not directory.exists() and not directory.is_symlink():
            directory.mkdir(mode=0o755)
        metadata = directory.lstat()
        if not stat.S_ISDIR(metadata.st_mode) or metadata.st_uid != 0 or metadata.st_mode & 0o022:
            fail('host installation parent must be a root-owned, non-writable directory: ' + str(directory))
    if path.exists() or path.is_symlink():
        metadata = path.lstat()
        if not stat.S_ISREG(metadata.st_mode) or metadata.st_uid != 0 or metadata.st_mode & 0o022:
            fail('existing host installation file has unsafe ownership or permissions: ' + str(path))
    atomic_write(path, content, mode)


def units(config):
    account = pwd.getpwnam(config['operator'])
    command = f'/usr/bin/python3 {PROGRAM}'
    return {
        'openparrot-stack.service': f'''[Unit]
Description=OpenParrot ordered Compose bootstrap
Requires=docker.service
After=docker.service
PartOf=docker.service
StartLimitIntervalSec=0

[Service]
Type=oneshot
User={account.pw_uid}
Group={account.pw_gid}
ExecStart={command} start-stack
ExecStop={command} stop-stack
RemainAfterExit=yes
Restart=on-failure
RestartSec=15
TimeoutStartSec=260
TimeoutStopSec=90

[Install]
WantedBy=multi-user.target docker.service
'''}


def install(args):
    if os.geteuid() != 0:
        fail('host installation requires sudo')
    config = render_config(args.root, args.operator, args.scenario)
    if CONFIG.exists():
        previous = json.loads(CONFIG.read_text())
        if any(previous.get(key) != config[key] for key in ('root', 'operator', 'scenario')):
            fail('another stack is registered; remove its host registration explicitly first')
    install_file(PROGRAM, Path(__file__).read_text(), 0o755)
    rendered = units(config)
    for name, content in rendered.items():
        install_file(Path('/etc/systemd/system') / name, content)
    config['unitSha256'] = {name: hashlib.sha256(content.encode()).hexdigest()
                            for name, content in rendered.items()}
    install_file(CONFIG, json.dumps(config, indent=2) + '\n')  # Non-secret registration only.
    subprocess.run(['systemctl', 'daemon-reload'], check=True)
    subprocess.run(['systemctl', 'enable', 'docker.service', 'openparrot-stack.service'], check=True)
    subprocess.run(['systemctl', 'restart', '--no-block', 'openparrot-stack.service'], check=True)
    print('Autostart registered. Check: systemctl status openparrot-stack.service')


def renewal_units(root, scenario, uid):
    if scenario not in SCENARIOS[1:] or not re.fullmatch(r"/[a-zA-Z0-9_./ -]+", str(root)):
        fail("unsafe scenario or systemd deployment path")
    name = f"openparrot-pki-{scenario}"
    return {
        name + ".service": f"""[Unit]
Description=Renew OpenParrot internal certificates for {scenario}
After=docker.service

[Service]
Type=oneshot
User={uid}
SupplementaryGroups=10001
UMask=0077
NoNewPrivileges=true
PrivateTmp=true
TimeoutStartSec=15min
ExecStart="{root}/openparrot" {scenario} pki-renew --scheduled
""",
        name + ".timer": f"""[Unit]
Description=Daily OpenParrot certificate check for {scenario}

[Timer]
OnCalendar=*-*-* 03:00:00
Persistent=true
AccuracySec=1min

[Install]
WantedBy=timers.target
"""}


def pki_timer(args):
    if os.geteuid() != 0:
        fail("timer installation requires sudo")
    root = Path(args.root).resolve(strict=True)
    name = f"openparrot-pki-{args.scenario}"
    unit_dir = Path("/etc/systemd/system")
    service = unit_dir / (name + ".service")
    if service.is_symlink() or (service.exists() and f'ExecStart="{root}/openparrot" ' not in service.read_text()):
        fail("another deployment is already registered for this scenario")
    if args.mode == "disable":
        subprocess.run(["systemctl", "disable", "--now", name + ".timer"], check=True)
        return
    scenario = root / args.scenario
    certs = scenario / "certs"
    uid = (scenario / ".env").lstat().st_uid
    if uid in (10001, 10002) or (scenario / ".env").is_symlink():
        fail("unsafe deployment operator")
    for path in (scenario, certs, certs / "online"):
        info = path.lstat()
        if not stat.S_ISDIR(info.st_mode) or info.st_mode & 0o022:
            fail("unsafe deployment directory")
    if uid == 0:
        for path in [*root.parents, root, scenario, root / "common", root / "common/scripts",
                     root / "openparrot", root / "common/scripts/mesh_pki.py"]:
            info = path.lstat()
            if info.st_uid or info.st_mode & 0o022 or stat.S_ISLNK(info.st_mode):
                fail("root-operated renewal requires protected root-owned deployment paths")
    if any((certs / path).exists() for path in ("authority", "internal-ca.key")):
        fail("move the root CA signing directory offline before enabling renewal")
    key = (certs / "online/intermediate.key").lstat()
    if (not stat.S_ISREG(key.st_mode) or key.st_mode & 0o077 or key.st_uid != uid
            or not (certs / "intermediate.crt").is_file()):
        fail("run pki-setup as the deployment operator first")
    for filename, content in renewal_units(root, args.scenario, uid).items():
        install_file(unit_dir / filename, content)
    subprocess.run(["systemctl", "daemon-reload"], check=True)
    subprocess.run(["systemctl", "enable", "--now", name + ".timer"], check=True)
    print(f"Daily renewal enabled. Check journalctl -u {name}.service")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    actions = parser.add_subparsers(dest='action', required=True)
    setup = actions.add_parser('install')
    setup.add_argument('--root', required=True, help='backend root for source; deployments root for release scenarios')
    setup.add_argument('--operator', required=True)
    setup.add_argument('--scenario', choices=SCENARIOS, default='source')
    for action in ('start-stack', 'stop-stack'):
        actions.add_parser(action)
    timer = actions.add_parser("pki-timer")
    timer.add_argument("--root", required=True)
    timer.add_argument("--scenario", choices=SCENARIOS[1:], required=True)
    timer.add_argument("mode", choices=["enable", "disable"])
    args = parser.parse_args()
    if args.action == "pki-timer":
        pki_timer(args)
        return
    if args.action == 'install':
        install(args)
        return
    config = json.loads(CONFIG.read_text())
    if os.getuid() != pwd.getpwnam(config['operator']).pw_uid:
        fail('run Compose as the registered operator')
    command = compose_command(config)
    if args.action == 'start-stack':
        if config['scenario'] != 'source':
            subprocess.run([str(Path(config['root']) / 'openparrot'), config['scenario'], 'validate'],
                           env=environment(), check=True)
        command += ['up', '-d', '--remove-orphans', '--no-build', '--pull', 'never', '--wait', '--wait-timeout', '120']
    else:
        command += ['stop', '--timeout', '30']
    subprocess.run(command, env=environment(), cwd=config['root'], check=True)


if __name__ == '__main__':
    try:
        main()
    except (ValueError, OSError, KeyError, subprocess.SubprocessError) as error:
        print('openparrot-host: ' + str(error), file=sys.stderr)
        sys.exit(1)
