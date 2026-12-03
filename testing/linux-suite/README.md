# Native Linux test environment

The .NET/PostgreSQL suite runs on Linux with the .NET 10 SDK, Git, OpenSSL and `xxd`. JWT deployment fixtures execute the real maintenance scripts and validate the generated RSA verification keys. Missing tools fail the suite; they are not skipped.

Build the test image with `docker build -t openparrot-linux-tests -f testing/linux-suite/Dockerfile .`. Mount a disposable source checkout at `/repo`, a writable results directory at `/results`, the Docker socket for Testcontainers, and an existing NuGet cache at `/root/.nuget/packages`. Run `dotnet test services/OpenParrot.Tests/OpenParrot.Tests.csproj --logger 'trx;LogFileName=linux.trx' --results-directory /results`. On Docker Desktop set `TESTCONTAINERS_HOST_OVERRIDE=host.docker.internal`; on a native host use the reachable Docker host address. The Docker socket is restricted to the disposable test environment, never application services.


See [resilience operations](../../docs/operations/resilience.md).

The deployment/publication tests execute temporary command stubs. If their temporary directory is a container tmpfs, it must allow execution (for example `/tmp:rw,nosuid,nodev,exec,size=128m`) inside that disposable test container. Keep application mount policies unchanged. The bundle metadata test uses a synthetic license fixture and does not require generated release notices.
