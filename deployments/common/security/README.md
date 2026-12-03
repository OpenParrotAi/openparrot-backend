# Linux runtime security profiles

`openparrot-default.apparmor` is the mandatory AppArmor profile for compatible
Linux release hosts. Load it before starting the stack:

```sh
sudo apparmor_parser -r deployments/common/security/openparrot-default.apparmor
```

Fish:

```fish
sudo apparmor_parser -r deployments/common/security/openparrot-default.apparmor
```

Then include `deployments/common/compose/linux-apparmor.yml` after the secure
Compose file and before the scenario overlay. Portable Docker environments that
do not implement AppArmor may omit this one overlay; read-only roots, non-root
users, dropped capabilities, `no-new-privileges`, and resource limits remain
mandatory.

The profile deliberately denies mount, ptrace, kernel/module administration,
and writes to kernel/security control paths. Application filesystem access is
still constrained by the read-only root and explicit Compose mounts.
