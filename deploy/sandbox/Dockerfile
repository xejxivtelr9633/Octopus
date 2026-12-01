# Octopus Official Sandbox Base Image (multi-arch linux/amd64, linux/arm64)
# Pre-installs common developer toolchains, coding agent CLIs, and the lightweight HTTP signal hook forwarder.
# Build locally from repo root:
#   docker build -f deploy/sandbox/Dockerfile -t octopus-sandbox:local .

FROM ubuntu:24.04
ARG DEBIAN_FRONTEND=noninteractive

RUN apt-get update && apt-get install -y --no-install-recommends \
        ca-certificates \
        curl \
        git \
        jq \
        ripgrep \
        fd-find \
        build-essential \
        python3 \
        python3-pip \
        python3-venv \
        unzip \
        locales \
        openssh-client \
    && locale-gen en_US.UTF-8 \
    && rm -rf /var/lib/apt/lists/*

# Reuse/rename default uid 1000 user to non-root "octo".
RUN if id -u ubuntu >/dev/null 2>&1; then \
        usermod -l octo -d /home/octo -m ubuntu && groupmod -n octo ubuntu; \
    else \
        useradd -m -u 1000 -s /bin/bash octo; \
    fi

# Install latest Node LTS (via fnm), latest npm, pnpm, uv, latest stable Python (via uv),
# and common coding agent CLIs into shared /usr/local/share/octo-tools.
ENV FNM_DIR=/usr/local/share/octo-tools/fnm \
    UV_INSTALL_DIR=/usr/local/bin \
    UV_PYTHON_INSTALL_DIR=/usr/local/share/octo-tools/python \
    NPM_CONFIG_PREFIX=/usr/local/share/octo-tools/npm
RUN mkdir -p "${FNM_DIR}" "${NPM_CONFIG_PREFIX}" "${UV_PYTHON_INSTALL_DIR}" /workspace \
    && curl -fsSL https://fnm.vercel.app/install | bash -s -- --install-dir /usr/local/bin --skip-shell \
    && fnm install --lts \
    && NODE_HOME="$(ls -d "${FNM_DIR}"/node-versions/v*/installation | sort -V | tail -1)" \
    && ln -sf "${NODE_HOME}/bin/node" /usr/local/bin/node \
    && ln -sf "${NODE_HOME}/bin/npm" /usr/local/bin/npm \
    && ln -sf "${NODE_HOME}/bin/npx" /usr/local/bin/npx \
    && ln -sf "${NODE_HOME}/bin/corepack" /usr/local/bin/corepack \
    && curl -LsSf https://astral.sh/uv/install.sh | sh \
    && uv python install \
    && PY_HOME="$(ls -d "${UV_PYTHON_INSTALL_DIR}"/cpython-3*/bin | sort -V | tail -1)" \
    && ln -sf "${PY_HOME}/python3" /usr/local/bin/python3 \
    && ln -sf "${PY_HOME}/python3" /usr/local/bin/python \
    && ln -sf "${PY_HOME}/pip3" /usr/local/bin/pip3 \
    && ln -sf "${PY_HOME}/pip3" /usr/local/bin/pip \
    && npm install -g npm@latest \
    && npm install -g pnpm @anthropic-ai/claude-code @openai/codex \
    && chown -R octo:octo /usr/local/share/octo-tools /workspace

# Install lightweight HTTP signal forwarder for Octopus sidebar agent status reporting.
COPY deploy/sandbox/octopus-sandbox-signal /usr/local/bin/octopus-sandbox-signal
RUN chmod 0755 /usr/local/bin/octopus-sandbox-signal

ENV HOME=/home/octo \
    LANG=en_US.UTF-8 \
    LC_ALL=en_US.UTF-8 \
    PATH="/usr/local/share/octo-tools/npm/bin:/home/octo/.local/bin:${PATH}"

USER octo
WORKDIR /workspace

CMD ["/bin/sh", "-c", "trap 'exit 0' TERM INT; while true; do sleep 3600 & wait $!; done"]
