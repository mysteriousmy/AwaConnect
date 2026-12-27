# Build from the published server archive. No base-image pull or package manager.
FROM scratch
WORKDIR /opt/awaconnect
COPY --chmod=0555 server/awaconnect-server ./awaconnect-server
USER 1654:1654
EXPOSE 7443/tcp 7443/udp
ENTRYPOINT ["/opt/awaconnect/awaconnect-server"]
CMD ["serve", "--data", "/state", "--admin-port", "0"]
HEALTHCHECK --interval=45s --timeout=8s --start-period=10s --retries=3 CMD ["/opt/awaconnect/awaconnect-server", "health", "--data", "/state"]
