# Security policy

## Reporting a vulnerability

Please do not open a public issue for a security problem. Report it privately through
[GitHub private vulnerability reporting](https://github.com/jf3tt/android-camera/security/advisories/new)
(Security → Report a vulnerability). Include the version, Windows build, steps to reproduce and the impact.
You should get an answer within a week. Fixes are released as a new version; the advisory is published once
a fixed release is out.

Only the latest release is supported.

## Scope

In scope: the app, the installer, the Windows 11 camera source (`AndroidCameraSource.dll`, registered as an
in-process COM server for Windows Camera Frame Server), the softcam filter build, credential storage
(DPAPI) and the scripts in this repository. Problems in scrcpy, adb, ffmpeg or Windows itself belong to
those projects.

## Continuous integration

CI and releases run on a self-hosted runner. Workflow jobs do not run for pull requests from forks, and
runs from outside contributors require a maintainer's approval. Please do not change files under
`.github/workflows` in a pull request unless the change is discussed first.
