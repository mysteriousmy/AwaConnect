ARG TARGETARCH
FROM scratch AS payload-amd64
ADD --unpack=true --checksum=sha256:eb8ee2be3973d7996d0629cb6b26945524b151409cbfbde5e0a858e42b8250dd https://github.com/mysteriousmy/AwaConnect/releases/download/v0.1.2/AwaConnect-0.1.2-linux-x64-server.tar.gz /download/
FROM scratch AS payload-arm64
ADD --unpack=true --checksum=sha256:a1baa12194bc558d3196473e4bcc693270fa23fe97512072aefa327c08992c5e https://github.com/mysteriousmy/AwaConnect/releases/download/v0.1.2/AwaConnect-0.1.2-linux-arm64-server.tar.gz /download/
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
EXPOSE 7443/tcp 7443/udp
ENTRYPOINT ["/opt/awaconnect/awaconnect-server"]
CMD ["serve"]
HEALTHCHECK --interval=30s --timeout=8s --start-period=15s --start-interval=2s --retries=3 CMD ["/opt/awaconnect/awaconnect-server", "health"]
