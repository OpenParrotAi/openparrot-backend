# Build context is produced by scripts/publication/traefik_image.py prepare.
FROM alpine@sha256:f59abe656b692d901e184be3445e084786602108599d2a51d229c0f5a48c71bf AS materials
ARG TARGETARCH
COPY packages/${TARGETARCH}/ /packages/
RUN --network=none apk add --no-network /packages/*.apk

FROM scratch
ARG TARGETARCH
LABEL org.opencontainers.image.title="OpenParrot Traefik" \
      org.opencontainers.image.version="3.7.22-r1" \
      org.opencontainers.image.source="https://github.com/OpenParrotAi/openparrot-backend" \
      org.opencontainers.image.licenses="NOASSERTION" \
      org.opencontainers.image.description="Official Traefik binary; per-component original licenses in /usr/share/licenses/traefik"
COPY --from=materials /etc/ssl/certs/ca-certificates.crt /etc/ssl/certs/ca-certificates.crt
COPY --from=materials /usr/share/zoneinfo/ /usr/share/zoneinfo/
COPY binaries/${TARGETARCH}/traefik /usr/bin/traefik
COPY notices/ /usr/share/licenses/traefik/
USER 65532:10001
ENV SSL_CERT_FILE=/etc/ssl/certs/ca-certificates.crt TZ=UTC
EXPOSE 8080 8443
ENTRYPOINT ["/usr/bin/traefik"]
