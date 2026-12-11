# Container CI Ubuntu sources

On 2026-12-11, both container jobs in run `48709372565` failed because the CI-only Princeton HTTPS mirror refused connections. Application tests passed. CI now selects the Dockerfiles' existing `canonical` source mode instead of forcing that alternate mirror.

The Dockerfiles are unchanged. Both runtime images retain HTTPS archive/security URLs, the Ubuntu archive keyring `Signed-By` requirement, fail-closed apt updates, bounded retries/timeouts, and the installed `perl-base >= 5.38.2-3.2ubuntu0.6` security floor. No unsigned repositories, TLS bypass, package downgrade, automatic fallback, or runtime/deployment change is introduced. Other callers may still explicitly select the existing alternate source mode.

Run `python3 -m unittest discover -s scripts -p 'test_container_apt_sources.py' -v`. The same guard runs before each CI container build. Complete recovery requires both actual Docker builds and existing runtime/vulnerability checks to pass on the repair's exact head. HTTP 200 responses from canonical `InRelease` endpoints establish reachability only, not package-signature verification or a successful image build.
