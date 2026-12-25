# The .NET version has to track <TargetFramework> in Directory.Build.props.
# This image already carries make, git and gcc.
#
# The leading 3 is the image's own version, and it matters: the 1- tags were last built in October
# 2025, so 1-10.0-noble holds a .NET 10 release candidate, not the release. Released .NET 10 comes
# on Ubuntu only, and this is noble rather than resolute because the docker-outside-of-docker
# feature, at the version devcontainer-lock.json pins, cannot install its CLI on resolute.
FROM mcr.microsoft.com/devcontainers/dotnet:3-10.0-noble

# tmux is baked into the image rather than installed at postCreate: the claude-tmux shim
# needs it, and an image layer is cached, always present, and costs no apt round-trip - nor
# a network flake - on every rebuild.
# sqlite3 rides along for the same reason: audit/audit.sh keeps its findings database in
# SQLite and shells out to the CLI for every read and write, so the audit kit is inert
# without it.
RUN apt-get update \
    && export DEBIAN_FRONTEND=noninteractive \
    && apt-get install -y --no-install-recommends tmux sqlite3 \
    && apt-get clean \
    && rm -rf /var/lib/apt/lists/*

# Claude Code. Installed as the user that will actually run it, because the installer is
# per-user: it drops a versioned binary in ~/.local/share/claude and links it from
# ~/.local/bin, which this base image already has on PATH for both login and interactive
# shells. A native binary, so it does not need the Node feature - which is layered on after
# this build anyway and so would not be available here.
USER vscode
RUN curl -fsSL https://claude.ai/install.sh | bash

# Back to root: devcontainer features are layered on top of this image and install as root.
USER root
