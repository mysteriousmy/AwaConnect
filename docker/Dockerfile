ARG TARGETARCH
FROM scratch AS payload-amd64
ADD --unpack=true --checksum=sha256:f74fa71e829e2e3d28a95d09553b7336deddfe99c0561b369bbf54354f55cf5b https://github.com/mysteriousmy/AwaConnect/releases/download/v0.2.0/AwaConnect-0.2.0-linux-x64-server.tar.gz /download/
FROM scratch AS payload-arm64
ADD --unpack=true --checksum=sha256:f41f9e8c3eb820cdb2d983218fffe85c15bdde343a421bc31fe0d8e05bf298c0 https://github.com/mysteriousmy/AwaConnect/releases/download/v0.2.0/AwaConnect-0.2.0-linux-arm64-server.tar.gz /download/
FROM payload-${TARGETARCH} AS payload
FROM scratch AS empty
WORKDIR /skeleton/state

FROM scratch
LABEL org.opencontainers.image.title="AwaConnect Server" \
      org.opencontainers.image.source="https://github.com/mysteriousmy/AwaConnect"
COPY --from=empty --chown=1654:1654 --chmod=0700 /skeleton/ /
WORKDIR /opt/awaconnect
COPY --from=payload --chmod=0555 /download/AwaConnect-*/server/awaconnect-server ./awaconnect-server
USER 1654:1654
# scratch has no passwd entry. The .NET HTTPS stack needs HOME.
ENV HOME=/tmp AWA_DATA=/state AWA_SETUP=true AWA_LISTEN=0.0.0.0 AWA_ADMIN_PORT=0
EXPOSE 7443/tcp 7443/udp 7444/udp
ENTRYPOINT ["/opt/awaconnect/awaconnect-server"]
CMD ["serve"]
HEALTHCHECK --interval=30s --timeout=8s --start-period=15s --start-interval=2s --retries=3 CMD ["/opt/awaconnect/awaconnect-server", "health"]
