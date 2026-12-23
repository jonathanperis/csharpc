# csharpc with a full host toolchain (clang/lld) so `docker run … csharpc app.cs` works with no
# host install beyond Docker. libLLVM ships inside the release bundle; apt supplies clang 20.
# Build context must include the extracted linux-x64 bundle at docker-bundle/ (see release.yml).
FROM ubuntu:24.04@sha256:541f4bc68ba6724c7bbf055e3f8e9fd1be134f690a5521a22e7904249ed82f09

RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
      clang-20 lld-20 ca-certificates \
 && ln -sf /usr/bin/clang-20 /usr/local/bin/clang \
 && ln -sf /usr/bin/ld.lld-20 /usr/local/bin/ld.lld \
 && rm -rf /var/lib/apt/lists/*

COPY docker-bundle/ /opt/csharpc/
ENV PATH="/opt/csharpc:${PATH}"
WORKDIR /work
ENTRYPOINT ["csharpc"]
