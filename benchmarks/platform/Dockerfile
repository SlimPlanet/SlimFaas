# Test instrumentation inherits the exact runtime image under comparison.
ARG RUNTIME_IMAGE
FROM mcr.microsoft.com/dotnet/sdk:11.0.101-alpine3.25 AS tools
WORKDIR /source
COPY . .
RUN dotnet publish benchmarks/SlimFaas.Benchmarks -c Release -r linux-musl-arm64 \
      --self-contained true -p:PublishAot=false -p:PublishTrimmed=false -p:SkipClientAppBuild=true -o /tools/benchmark && \
    dotnet publish tools/SlimFaas.MemoryLab -c Release -r linux-musl-arm64 \
      --self-contained true -p:PublishAot=false -p:PublishTrimmed=false -o /tools/memorylab

FROM ${RUNTIME_IMAGE}
USER root
RUN apk add --no-cache bash python3 py3-pip util-linux iproute2 iptables e2fsprogs
COPY --from=tools /tools /tools
COPY .bin /src/.bin
COPY tests/SlimFaas.Tests/Local/chaos_function.py /src/tests/SlimFaas.Tests/Local/chaos_function.py
COPY client/python/slimfaas-client /src/client/python/slimfaas-client
# Keep the Python version markers so pip selects the matching locked wheel.
RUN python3 - <<'PY' > /tmp/validation-requirements.txt
import tomllib
from pathlib import Path

lock = tomllib.loads(Path("/src/client/python/slimfaas-client/uv.lock").read_text())
for package in lock["package"]:
    if package["name"] == "websockets":
        for marker in package.get("resolution-markers", [""]):
            print("websockets==" + package["version"] + ("; " + marker if marker else ""))
PY
RUN python3 -m venv /opt/validation && \
    /opt/validation/bin/pip install --no-deps --only-binary=:all: -r /tmp/validation-requirements.txt && \
    /opt/validation/bin/python -c 'import websockets' && \
    rm /tmp/validation-requirements.txt
ENV PATH="/opt/validation/bin:${PATH}" \
    PYTHONPATH="/src/client/python/slimfaas-client/src"
WORKDIR /src
ENTRYPOINT ["/bin/sh", "/src/.bin/platform-entrypoint.sh"]
