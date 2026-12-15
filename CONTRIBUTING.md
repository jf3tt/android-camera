# Contributing

Issues and pull requests are welcome.

- **Bugs:** open an issue with the app version, Windows build, phone model and Android version (or iPhone),
  the steps, and the relevant lines of `%LOCALAPPDATA%\AndroidCamera\androidcamera.log`. Check the log for
  stream addresses or other private data before you attach it.
- **Changes:** fork, create a branch, keep the change focused and add or update tests in `tests/`.
  Run `dotnet build AndroidCamera.sln -c Release` and `dotnet test AndroidCamera.sln -c Release` before you
  open the pull request (build requirements are in the [README](README.md#build-net-9-sdk-windows-x64)).
- **CI:** the build runs on a self-hosted runner, so it does not run automatically for pull requests from
  forks; a maintainer builds and tests them. Do not change `.github/workflows` without discussing it first.
- **Security problems:** report them privately as described in [SECURITY.md](SECURITY.md).

By contributing you agree that your contribution is licensed under the [MIT License](LICENSE).
