FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble-aot@sha256:4dc7c1facbf2dac7a39f38eb8517d32632b4caf4aae97b8647b75c2ac015b9d5
WORKDIR /src
# 构建上下文是仓库根（S1-KUN-020）：本目录的项目从源码编译仓库根 src/ 下的 Kun 项目。
# 在仓库根运行 tools/Kun.Audit.Postgres.Probe/README.md 中的构建命令。
COPY . .
WORKDIR /src
ARG TARGETARCH
RUN case "$TARGETARCH" in arm64) native_audit_rid=linux-arm64 ;; amd64) native_audit_rid=linux-x64 ;; *) exit 2 ;; esac && \
    dotnet publish tools/Kun.Audit.Postgres.Probe -c Release -r "$native_audit_rid" -p:IlcTreatWarningsAsErrors=true -p:TrimmerSingleWarn=false -o /probe && \
    test -x /probe/Kun.Audit.Postgres.Probe && test ! -e /probe/Kun.Audit.Postgres.Probe.dll
ENTRYPOINT ["/probe/Kun.Audit.Postgres.Probe"]
