# The signed Linux server archive is the complete (offline) build context.
# Keep state as a source entry. On Docker 28, --chmod does not apply to the
# implicit destination directory when copying an empty directory's contents.
FROM scratch AS empty
WORKDIR /skeleton/state

FROM scratch
LABEL org.opencontainers.image.title="AwaConnect Server" \
      org.opencontainers.image.source="https://github.com/mysteriousmy/AwaConnect"
COPY --from=empty --chown=1654:1654 --chmod=0700 /skeleton/ /
WORKDIR /opt/awaconnect
COPY --chmod=0555 server/awaconnect-server ./awaconnect-server
USER 1654:1654
# scratch has no passwd entry. The .NET HTTPS stack needs HOME.
ENV HOME=/tmp AWA_DATA=/state AWA_SETUP=true AWA_LISTEN=0.0.0.0 AWA_ADMIN_PORT=0
EXPOSE 7443/tcp 7443/udp 7444/udp
ENTRYPOINT ["/opt/awaconnect/awaconnect-server"]
CMD ["serve"]
HEALTHCHECK --interval=30s --timeout=8s --start-period=15s --start-interval=2s --retries=3 CMD ["/opt/awaconnect/awaconnect-server", "health"]
