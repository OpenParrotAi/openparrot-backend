# Rooted filesystem hostile-runtime fixture

This fixture runs `RootedFileSystemTests` through the real Linux `openat2(2)` backend on both glibc and musl .NET images. The tests cover normalized-path rejection, root/intermediate/final links, multiply linked files, special files, atomic replacement, no-replace moves, descriptor-anchored parent-swap races, and recursive deletion that does not follow links.

Each container also mounts a different filesystem at `/fixture/root/nested`; the suite verifies that `RESOLVE_NO_XDEV` rejects the nested mount. The `openat2` syscall number used by the implementation is shared by Linux x64 and arm64, so the same fixture runs natively on either Docker architecture.

Run from the repository root:

```sh
testing/security-filesystem/run.sh
```

Fish:

```fish
testing/security-filesystem/run.sh
```
