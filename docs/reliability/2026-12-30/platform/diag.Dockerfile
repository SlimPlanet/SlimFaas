ARG TOOLS
FROM alpine:3.25.0 AS cc
RUN apk add --no-cache build-base linux-headers
COPY flows.c /flows.c
RUN gcc -O2 -Wall -Wextra -Werror -static /flows.c -o /flows
FROM ${TOOLS}
COPY --from=cc /flows /flows
COPY meter /meter
COPY sweep /tools/sweep
COPY resident.py local.sh /study/
