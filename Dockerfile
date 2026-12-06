# syntax=docker/dockerfile:1
FROM node:24-bookworm-slim AS financial-ui
WORKDIR /src/bliss-frontend
COPY bliss-frontend/package.json bliss-frontend/package-lock.json ./
# Optional public CA bundle for proxy-managed builds; never copied into image layers.
RUN --mount=type=secret,id=proxy_ca \
    if [ -f /run/secrets/proxy_ca ]; then export NODE_EXTRA_CA_CERTS=/run/secrets/proxy_ca; fi; \
    npm ci --ignore-scripts --strict-ssl=true
COPY bliss-frontend/ ./
RUN npm test && npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src
COPY . .
COPY --from=financial-ui /src/frontend/operations/financial-review/ ./frontend/operations/financial-review/
RUN --mount=type=secret,id=proxy_ca \
    if [ -f /run/secrets/proxy_ca ]; then export SSL_CERT_FILE=/run/secrets/proxy_ca; fi; \
    dotnet publish Bliss.Api/Bliss.Api.csproj -c Release -o /app/publish /p:UseAppHost=false \
    && test -s /app/publish/frontend/operations/financial-review/index.html \
    && sh scripts/package-academy-references.sh /src/assets/alpha-prototypes/creative-academy /app/publish/assets/alpha-prototypes/creative-academy \
    && install -m 0644 /src/assets/alpha-prototypes/OWNER-REGRESSION-BASELINES.tsv /app/publish/assets/alpha-prototypes/OWNER-REGRESSION-BASELINES.tsv \
    && cmp /src/assets/alpha-prototypes/OWNER-REGRESSION-BASELINES.tsv /app/publish/assets/alpha-prototypes/OWNER-REGRESSION-BASELINES.tsv \
    && install -m 0644 /src/assets/alpha-prototypes/OWNER-GEOMETRY.tsv /app/publish/assets/alpha-prototypes/OWNER-GEOMETRY.tsv \
    && cmp /src/assets/alpha-prototypes/OWNER-GEOMETRY.tsv /app/publish/assets/alpha-prototypes/OWNER-GEOMETRY.tsv

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS runtime
WORKDIR /app
# Use Ubuntu-signed HTTPS repositories; CI may explicitly select one alternate mirror.
ARG UBUNTU_APT_SOURCE=canonical
RUN test -s /etc/ssl/certs/ca-certificates.crt \
    && test -s /etc/apt/sources.list.d/ubuntu.sources \
    && sed -i 's|http://archive.ubuntu.com/ubuntu|https://archive.ubuntu.com/ubuntu|g; s|http://security.ubuntu.com/ubuntu|https://security.ubuntu.com/ubuntu|g' /etc/apt/sources.list.d/ubuntu.sources \
    && case "$UBUNTU_APT_SOURCE" in \
         canonical) : ;; \
         princeton-ci) sed -i 's|https://archive.ubuntu.com/ubuntu|https://mirror.math.princeton.edu/pub/ubuntu/ubuntu|g; s|https://security.ubuntu.com/ubuntu|https://mirror.math.princeton.edu/pub/ubuntu/ubuntu|g' /etc/apt/sources.list.d/ubuntu.sources ;; \
         *) exit 2 ;; \
       esac \
    && grep -q '^Signed-By: /usr/share/keyrings/ubuntu-archive-keyring.gpg' /etc/apt/sources.list.d/ubuntu.sources \
    && ! grep -Eq '^URIs:.*http://' /etc/apt/sources.list.d/ubuntu.sources \
    && apt-get -o Acquire::Retries=3 -o Acquire::https::Timeout=30 -o APT::Update::Error-Mode=any update \
    && apt-cache policy perl-base \
    && apt-get -o Acquire::Retries=3 -o Acquire::https::Timeout=30 install -y --no-install-recommends ffmpeg fonts-dejavu-core perl-base \
    && dpkg --compare-versions "$(dpkg-query -W -f='${Version}' perl-base)" ge '5.38.2-3.2ubuntu0.6' \
    && dpkg-query -W -f='perl-base installed: ${Version}\n' perl-base \
    && rm -rf /var/lib/apt/lists/*
COPY --from=build /app/publish .
ARG SOURCE_REVISION=unknown
LABEL org.opencontainers.image.revision=$SOURCE_REVISION
ENV ASPNETCORE_ENVIRONMENT=Production
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Bliss.Api.dll"]
