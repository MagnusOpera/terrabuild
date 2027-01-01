FROM ubuntu:24.04
RUN apt-get update && apt-get install -y --no-install-recommends clang ca-certificates git curl && rm -rf /var/lib/apt/lists/*
ARG TARGETARCH
RUN case "$TARGETARCH" in \
      arm64) arch=arm64; digest=db755c912a1de54152ba1cb7bebcc0cf7266356416df4f29e650df3bae96a387 ;; \
      amd64) arch=x86_64; digest=634709a5df3dcea0b6922ad6d48c426cfe92987f1457c4a13e678ab4915cf1ab ;; \
      *) exit 1 ;; \
    esac && \
    curl -fsSL --retry 3 "https://github.com/anomalyco/blood/releases/download/v0.0.30/blood-0.0.30-linux-${arch}.tar.gz" -o /tmp/blood.tar.gz && \
    echo "$digest  /tmp/blood.tar.gz" | sha256sum -c - && \
    mkdir /opt/blood && tar -xzf /tmp/blood.tar.gz -C /opt/blood && rm /tmp/blood.tar.gz
ENV PATH="/opt/blood:${PATH}"
RUN blood --version
