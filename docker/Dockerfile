ARG TARGETARCH
FROM scratch AS payload-amd64
ADD --unpack=true --checksum=sha256:237f02b93ac0abc9e3a1afb4edbf388705018ab7b46ca9c42e5bb76401d90550 https://github.com/mysteriousmy/AwaConnect/releases/download/v0.2.1/AwaConnect-0.2.1-linux-x64-server.tar.gz /download/
FROM scratch AS payload-arm64
ADD --unpack=true --checksum=sha256:d106e796809844b7cee1117ef52cd388f32ace951667b5ac68ec46291fae6cb8 https://github.com/mysteriousmy/AwaConnect/releases/download/v0.2.1/AwaConnect-0.2.1-linux-arm64-server.tar.gz /download/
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
