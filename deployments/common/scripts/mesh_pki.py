#!/usr/bin/env python3
"""Internal mesh certificate inventory, issuance and coordinated publication."""
import argparse
import base64
import datetime as dt
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import stat
import subprocess
import sys
import tempfile
import time

NAMES = "connect route session settings identity monitor egress workspace traefik-client".split()
FILES = [name + suffix for name in NAMES for suffix in (".crt", ".key")]
ROOT = Path(__file__).resolve().parents[2]
DAY = 86400
UTC = dt.timezone.utc


def require(condition, message):
    if not condition:
        raise ValueError(message)


def directory(path, create=False):
    if create:
        path.mkdir(mode=0o700, exist_ok=True)
    st = path.lstat()
    require(stat.S_ISDIR(st.st_mode) and not st.st_mode & 0o022, f"unsafe directory: {path}")
    return path


def regular(path, private=False):
    st = path.lstat()
    require(stat.S_ISREG(st.st_mode) and not st.st_mode & (0o077 if private else 0o022),
            f"unsafe file or permissions: {path}")
    return path


def run(*command, data=None, timeout=60):
    return subprocess.run(command, input=data or b"", check=True, stdout=subprocess.PIPE,
                          timeout=timeout).stdout


def openssl(*args, data=None):
    return run("openssl", *args, data=data)


def public_pem(cert):
    # Never copy unparsed input (for example a PEM containing a private key) into other services.
    return openssl("x509", "-in", regular(cert), "-outform", "PEM")


def public_key(cert):
    return openssl("x509", "-in", regular(cert), "-pubkey", "-noout")


def check_pair(cert, key, private=False):
    require(public_key(cert) == openssl("pkey", "-in", regular(key, private), "-pubout"),
            f"private key does not match {cert.name}")


def expiry(cert):
    value = openssl("x509", "-in", regular(cert), "-noout", "-enddate").decode().strip()
    return dt.datetime.strptime(value, "notAfter=%b %d %H:%M:%S %Y GMT").replace(tzinfo=UTC)


def inventory(certs):
    names = ["internal-ca"]
    if (certs / "intermediate.crt").exists() or (certs / "intermediate.crt").is_symlink():
        names.append("intermediate")
    return {name: expiry(certs / (name + ".crt")) for name in names + NAMES}


def report(dates, warnings_only=False):
    now = dt.datetime.now(UTC)
    due = False
    for name, end in dates.items():
        remaining = (end - now).total_seconds()
        ca = name not in NAMES
        limit = (90 if ca else 30) * DAY
        due |= not ca and remaining <= limit
        level = ("EXPIRED" if remaining <= 0 else "CRITICAL" if remaining <= 7 * DAY
                 else "WARNING" if remaining <= (90 if ca else 14) * DAY
                 else "DUE" if remaining <= limit else "OK")
        if not warnings_only or level != "OK":
            priority = {"EXPIRED": 2, "CRITICAL": 2, "WARNING": 4, "DUE": 5, "OK": 6}[level]
            prefix = f"<{priority}>" if os.environ.get("JOURNAL_STREAM") else ""
            print(f"{prefix}{name:16} {end:%Y-%m-%d %H:%M UTC}  {level}",
                  file=sys.stderr if warnings_only else sys.stdout)
    return due


def verify(certs):
    root = regular(certs / "internal-ca.crt")
    issuer = certs / "intermediate.crt"
    options = ["-CAfile", root, "-no-CApath", "-no-CAstore"]
    openssl("verify", *options, root)
    if issuer.exists():
        openssl("verify", *options, regular(issuer))
        options += ["-untrusted", issuer]
    for name in NAMES:
        cert = certs / (name + ".crt")
        check_pair(cert, certs / (name + ".key"))
        host = "openparrotai-" + ("traefik" if name == "traefik-client" else name)
        san = openssl("x509", "-in", cert, "-noout", "-ext", "subjectAltName").decode()
        require("DNS:" + host in [entry.strip() for entry in san.partition("\n")[2].split(",")],
                f"missing exact Compose DNS name in {name}")
        for purpose in (["sslclient"] if name == "traefik-client" else ["sslclient", "sslserver"]):
            openssl("verify", *options, "-purpose", purpose, "-verify_hostname", host, cert)


def issue(stage, name, signer, signer_key, days):
    key, cert, csr = (stage / (name + ext) for ext in (".key", ".crt", ".csr"))
    profile = ROOT / "common/pki" / (name + ".cnf")
    openssl("ecparam", "-name", "prime256v1", "-genkey", "-noout", "-out", key)
    openssl("req", "-new", "-key", key, "-out", csr, "-config", profile)
    openssl("x509", "-req", "-in", csr, "-CA", signer, "-CAkey", signer_key,
            "-set_serial", "0x" + secrets.token_hex(16), "-extfile", profile,
            "-extensions", "req_ext", "-out", cert, "-days", str(days), "-sha256")
    cert.chmod(0o644)


def stage_pairs(certs, stage, setup):
    root = regular(certs / "internal-ca.crt")
    shutil.copyfile(root, stage / root.name)
    now = dt.datetime.now(UTC)
    signer = root
    if setup or not (certs / "intermediate.crt").exists():
        require(setup or not (certs / "online").exists(),
                "missing intermediate certificate; restore it or run pki-setup while stopped")
        key = directory(certs / "authority") / "internal-ca.key"
        check_pair(root, key, True)
        if setup:
            require(expiry(root) > now + dt.timedelta(days=730), "rotate the root CA before issuing a two-year CA")
            issue(stage, "intermediate", root, key, 730)
            signer, key = stage / "intermediate.crt", stage / "intermediate.key"
    else:
        signer = regular(certs / "intermediate.crt")
        shutil.copyfile(signer, stage / signer.name)
        key = directory(certs / "online") / "intermediate.key"
    check_pair(signer, key, True)
    require(min(expiry(root), expiry(signer)) > now + dt.timedelta(days=90),
            "signing CA expires too soon; run pki-setup with the offline root or rotate the CA")
    for name in NAMES:
        issue(stage, name, signer, key, 90)
    verify(stage)


def replace_link(source, destination):
    temp = destination.with_name(".publish-" + secrets.token_hex(12))
    try:
        os.link(regular(source), temp, follow_symlinks=False)
        os.replace(temp, destination)
    finally:
        temp.unlink(missing_ok=True)


def generation(folder):
    target = os.readlink(folder / "current")
    require(re.fullmatch(r"g-[0-9a-f]{24}", target), "invalid mesh generation")
    return directory(folder / target)


def activate(folder, version):
    link = folder / (".current-" + secrets.token_hex(12))
    link.symlink_to(version)
    os.replace(link, folder / "current")


def payload(certs, name, dates, trust):
    extra = {"trust.pem": trust}
    if name == "monitor":
        extra["expiry.json"] = json.dumps({k: v.isoformat() for k, v in dates.items()}).encode()
    if name == "connect":
        extra["traefik-client.crt"] = public_pem(certs / "traefik-client.crt")
    return extra


def sync(certs, check=False):
    """Expose just one service pair per mount. Hard links share provisioned modes."""
    live = directory(certs / "live", create=not check)
    dates = inventory(certs)
    trust = public_pem(certs / "internal-ca.crt")
    if "intermediate" in dates:
        trust += public_pem(certs / "intermediate.crt")
    for name in NAMES:
        folder = directory(live / name, create=not check)
        pair = [regular(certs / (name + ext)) for ext in (".key", ".crt")]
        extra = payload(certs, name, dates, trust)
        if (folder / "current").is_symlink():
            active = generation(folder)
            if (all(regular(active / p.name).samefile(p) for p in pair)
                    and all(regular(active / f).read_bytes() == data for f, data in extra.items())):
                continue
        require(not check, f"stale runtime certificate for {name}; run init as the deployment operator")
        version = folder / ("g-" + secrets.token_hex(12))
        version.mkdir(mode=0o700)
        for p in pair:
            os.link(p, version / p.name, follow_symlinks=False)
        for filename, data in extra.items():
            output = version / filename
            output.write_bytes(data)
            output.chmod(0o644)
        version.chmod(0o755)
        folder.chmod(0o755)
        activate(folder, version.name)


def cli(scenario, *args):
    return run(ROOT / "openparrot", scenario, *args, timeout=180)


def health(scenario, certs):
    # Render the versioned Traefik paths before testing the backend and ingress.
    cli(scenario, "validate")
    # A successful connection alone could still be using the old Kestrel certificate.
    for name in NAMES[:-1]:
        spki = openssl("pkey", "-pubin", "-outform", "DER", data=public_key(certs / (name + ".crt")))
        pin = "sha256//" + base64.b64encode(hashlib.sha256(spki).digest()).decode()
        service = "openparrotai-" + name
        run("docker", "exec", service, "curl", "--max-time", "10", "-fsS", "--noproxy", "*",
            "--cacert", "/mesh/current/trust.pem", "--pinnedpubkey", pin,
            "--cert", f"/mesh/current/{name}.crt", "--key", f"/mesh/current/{name}.key",
            f"https://{service}:8443/healthz", timeout=15)
    cli(scenario, "smoke", "--health-only")


def wait_healthy(scenario, certs):
    for attempt in range(3):
        try:
            health(scenario, certs)
            return
        except subprocess.CalledProcessError:
            if attempt == 2:
                raise
            time.sleep(3)


def publish(certs, stage, setup, running):
    scenario = certs.parent.name
    backup = Path(tempfile.mkdtemp(prefix="previous-", dir=certs))
    files = list(FILES)
    if setup:
        directory(certs / "online", create=True)
        require(not (certs / "online").stat().st_mode & 0o077, "certs/online must be private")
        files += ["intermediate.crt", "online/intermediate.key"]
    for filename in files:
        dest = certs / filename
        if filename in FILES or dest.exists() or dest.is_symlink():
            os.link(regular(dest), backup / dest.name, follow_symlinks=False)
        if filename.endswith(".key") and filename in FILES:
            if running or os.geteuid() == 0 or 10001 in os.getgroups() or os.getegid() == 10001:
                os.chown(stage / filename, -1, 10001)
                (stage / filename).chmod(0o640)
    print(f"Protected recovery directory: {backup}", flush=True)
    old = {n: generation(certs / "live" / n).name for n in NAMES}
    marker = certs / ".publishing"
    with os.fdopen(os.open(marker, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), "w") as stream:
        json.dump({"backup": backup.name, "versions": old, "files": files}, stream)
        stream.flush()
        os.fsync(stream.fileno())
    try:
        for filename in files:
            dest = certs / filename
            replace_link(stage / dest.name, dest)
        sync(certs)
        if running:
            wait_healthy(scenario, certs)
    except BaseException:
        rollback(certs)
        if running:
            wait_healthy(scenario, certs)
        raise
    marker.unlink()
    # Leave only the current and immediately preceding generation visible to each service.
    for name in NAMES:
        folder = certs / "live" / name
        keep = {old[name], generation(folder).name}
        for entry in folder.iterdir():
            if re.fullmatch(r"g-[0-9a-f]{24}", entry.name) and entry.name not in keep:
                shutil.rmtree(directory(entry))
    print("All nine mesh pairs renewed. Run provision-permissions before startup." if not running
          else "Mesh certificates renewed and health checks passed.")


def rollback(certs):
    marker = regular(certs / ".publishing", True)
    record = json.loads(marker.read_text())
    require(re.fullmatch(r"previous-[a-z0-9_]{8}", record["backup"]), "invalid recovery directory")
    backup = directory(certs / record["backup"])
    files = record["files"]
    require(files in (FILES, FILES + ["intermediate.crt", "online/intermediate.key"]), "invalid recovery list")
    if files != FILES:
        directory(certs / "online")
    for filename in files:
        dest = certs / filename
        saved = backup / dest.name
        if filename in FILES or saved.exists():
            replace_link(saved, dest)
        else:
            dest.unlink(missing_ok=True)
    for name in NAMES:
        folder = directory(directory(certs / "live") / name)
        version = record["versions"][name]
        require(re.fullmatch(r"g-[0-9a-f]{24}", version), "invalid recovery generation")
        directory(folder / version)
        activate(folder, version)
    sync(certs, check=True)
    if files != FILES and not (backup / "intermediate.key").exists():
        (certs / "online").rmdir()
    marker.unlink()
    print("Previous certificate set restored.", file=sys.stderr)


def renew(certs, setup, force, scheduled):
    scenario = certs.parent.name
    if scheduled:
        require((certs / "intermediate.crt").is_file(), "automatic renewal requires pki-setup")
        require(not (certs / "authority").exists() and not (certs / "internal-ca.key").exists(),
                "move the root authority offline before automatic renewal")
        check_pair(certs / "intermediate.crt", directory(certs / "online") / "intermediate.key", True)
    due = report(inventory(certs), warnings_only=True)
    if not (setup or force or due):
        print("No internal service certificates due for renewal.")
        return
    if setup:
        require(not cli(scenario, "status", "--all", "--quiet").strip(),
                "stop the stack with down before changing the issuing CA")
        active = set()
    else:
        active = set(cli(scenario, "status", "--services", "--filter", "status=running").decode().split())
    if active:
        expected = {"openparrotai-" + n for n in NAMES[:-1]} | {"traefik"}
        require(expected <= active, "partial stack; restore all services or stop the stack before renewal")
    if active and os.geteuid() != 0 and 10001 not in os.getgroups() and os.getegid() != 10001:
        raise ValueError("live renewal needs group 10001; run via the timer, or stop and provision permissions")
    sync(certs, check=(certs / "live").exists())
    with tempfile.TemporaryDirectory(prefix=".issue-", dir=certs) as work:
        stage = Path(work)
        stage_pairs(certs, stage, setup)
        publish(certs, stage, setup, bool(active))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("scenario", choices=["home", "cloud-namecheap", "cloud-cloudflare", "local-images"])
    commands = parser.add_subparsers(dest="action", required=True)
    for name in ("sync", "validate", "pki-status", "pki-setup", "pki-recover"):
        commands.add_parser(name)
    renewal = commands.add_parser("pki-renew")
    renewal.add_argument("--force", action="store_true")
    renewal.add_argument("--scheduled", action="store_true", help=argparse.SUPPRESS)
    args = parser.parse_args()
    os.umask(0o077)
    certs = directory(directory(ROOT / args.scenario) / "certs")
    if args.action == "pki-status":
        report(inventory(certs))
        return
    if args.action == "validate":
        report(inventory(certs), warnings_only=True)
        verify(certs)
        sync(certs, check=True)
        return
    fd = os.open(certs, os.O_RDONLY | os.O_DIRECTORY)
    try:
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        if args.action == "pki-recover":
            rollback(certs)
            return
        require(not (certs / ".publishing").exists(), "interrupted renewal; run pki-recover first")
        if args.action == "sync":
            sync(certs)
        elif args.action == "pki-setup":
            renew(certs, True, True, False)
        else:
            renew(certs, False, args.force, args.scheduled)
    finally:
        os.close(fd)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, subprocess.SubprocessError) as exc:
        prefix = "<3>" if os.environ.get("JOURNAL_STREAM") else ""
        print(f"{prefix}openparrot PKI: {exc}", file=sys.stderr)
        sys.exit(1)
