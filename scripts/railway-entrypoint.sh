#!/bin/sh
set -eu
umask 077
if [ "$(id -u)" = 0 ]; then
    install -d -m 0700 -o app -g app /data/keys /data/secrets
    # Prospect demonstration media (clips, renders) lives on the volume, never under the root-owned
    # /app (GET /api/operations/routes failed with UnauthorizedAccessException on /app/App_Data).
    # Dedicated directory only; no recursive ownership change.
    if [ -z "${Demonstrations__Root:-}" ] || [ "${Demonstrations__Root:-}" = /data/demonstrations ]; then
        test ! -L /data/demonstrations
        install -d -m 0700 -o app -g app /data/demonstrations
    fi
    # Dedicated media directory: never change ownership of the volume root,
    # existing keys, or other application data recursively.
    if [ "${BLISS_DESIGNED_PREVIEW_CUSTODY:-}" = "YES" ]; then
        test ! -L /data/designed-previews
        install -d -m 0700 -o app -g app /data/designed-previews
    fi
    # Prepare only the dedicated private package directory on explicit opt-in.
    if [ "${BLISS_STARTER_PACKAGE_FILE_CUSTODY:-}" = "YES" ]; then
        test -d /data
        test ! -L /data
        test ! -L /data/starter-package-files
        install -d -m 0700 -o app -g app /data/starter-package-files
    fi
    exec setpriv --reuid=app --regid=app --init-groups --inh-caps=-all --ambient-caps=-all --no-new-privs /usr/local/bin/bliss-railway-entrypoint "$@"
fi
test "$(id -u)" -ne 0
# A strictly locked, credential-free interface preview may use ephemeral local
# data-protection keys. This does NOT make OIDC or advertiser registration usable.
# Production and any preview with an enabled auth/account feature must retain
# the existing externally provided encrypted-at-rest certificate requirement.
if [ -z "${BLISS_DP_CERTIFICATE_BASE64:-}" ] \
    && [ "${Runtime__RestrictedPreview:-}" = "true" ] \
    && [ "${Authentication__Enabled:-}" = "false" ] \
    && [ "${Authentication__SupabaseEnabled:-}" = "false" ] \
    && [ "${Authentication__AdvertiserRegistrationRequested:-}" = "false" ] \
    && [ "${Authentication__AdvertiserPrivacyRequestsRequested:-}" = "false" ] \
    && [ "${Authentication__AdvertiserSelfServiceRequested:-}" = "false" ]; then
    if [ -n "${Runtime__DataProtectionCertificatePath:-}" ] \
        || [ -n "${Runtime__DataProtectionCertificatePassword:-}" ]; then
        echo "Restricted preview refuses incomplete certificate configuration." >&2
        exit 2
    fi
    # Never reuse keys from a real session/volume. This directory disappears
    # with the preview container; the middleware denies all auth/write routes.
    export Runtime__DataProtectionKeysPath=/tmp/bliss-restricted-preview-keys
    export Demonstrations__Root="${Demonstrations__Root:-/tmp/bliss-restricted-preview-demonstrations}"
    echo "Bliss restricted interface preview: login and writes disabled."
    exec dotnet /app/Bliss.Api.dll "$@"
fi
: "${BLISS_DP_CERTIFICATE_BASE64:?Data protection certificate secret is required}"
: "${Runtime__DataProtectionCertificatePassword:?Certificate password is required}"
printf '%s' "$BLISS_DP_CERTIFICATE_BASE64" | base64 -d > /data/secrets/session.pfx.tmp
openssl pkcs12 -in /data/secrets/session.pfx.tmp -passin env:Runtime__DataProtectionCertificatePassword -noout >/dev/null 2>&1
chmod 0600 /data/secrets/session.pfx.tmp
mv /data/secrets/session.pfx.tmp /data/secrets/session.pfx
if [ -n "${BLISS_DATABASE_CA_PEM:-}" ]; then
    printf '%s\n' "$BLISS_DATABASE_CA_PEM" > /data/secrets/database-ca.pem
    openssl x509 -in /data/secrets/database-ca.pem -noout >/dev/null
    chmod 0600 /data/secrets/database-ca.pem
fi
test -w /data/keys
if [ -z "${Demonstrations__Root:-}" ] || [ "${Demonstrations__Root:-}" = /data/demonstrations ]; then
    export Demonstrations__Root=/data/demonstrations
    test ! -L /data/demonstrations
    test -d /data/demonstrations
    test -w /data/demonstrations
    echo "BLISS_DEMONSTRATIONS_DIRECTORY_READY"
fi
if [ "${BLISS_DESIGNED_PREVIEW_CUSTODY:-}" = "YES" ]; then
    test -d /data/designed-previews
    test ! -L /data/designed-previews
    test -w /data/designed-previews
    echo "BLISS_DESIGNED_PREVIEW_CUSTODY_DIRECTORY_READY"
fi
if [ "${BLISS_STARTER_PACKAGE_FILE_CUSTODY:-}" = "YES" ]; then
    test ! -L /data
    test -d /data/starter-package-files
    test ! -L /data/starter-package-files
    test -w /data/starter-package-files
    echo "BLISS_STARTER_PACKAGE_CUSTODY_DIRECTORY_READY"
fi
unset BLISS_DP_CERTIFICATE_BASE64
echo "Bliss persistent session storage prepared; launching as UID $(id -u)."
exec dotnet /app/Bliss.Api.dll "$@"
