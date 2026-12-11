import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


class ContainerAptSourcesTests(unittest.TestCase):
    def test_ci_selects_canonical_repositories_and_checks_before_build(self):
        workflow = (ROOT / ".github/workflows/dotnet-ci.yml").read_text()
        self.assertTrue("--build-arg UBUNTU_APT_SOURCE=canonical" in workflow,
                        "CI must select the existing signed canonical Ubuntu sources")
        self.assertNotIn("--build-arg UBUNTU_APT_SOURCE=princeton-ci", workflow)
        check = workflow.index("test_container_apt_sources.py")
        self.assertLess(check, workflow.index("- name: Build Docker image"))

    def test_both_runtime_images_keep_https_and_ubuntu_signature_checks(self):
        for name in ("Dockerfile", "Dockerfile.railway"):
            with self.subTest(dockerfile=name):
                source = (ROOT / name).read_text()
                self.assertIn("ARG UBUNTU_APT_SOURCE=canonical", source)
                self.assertIn("https://archive.ubuntu.com/ubuntu", source)
                self.assertIn("https://security.ubuntu.com/ubuntu", source)
                self.assertIn("Signed-By: /usr/share/keyrings/ubuntu-archive-keyring.gpg", source)
                self.assertIn("! grep -Eq '^URIs:.*http://'", source)
                self.assertIsNone(re.search(
                    r"--allow-unauthenticated|trusted=yes|Verify-Peer=false|"
                    r"AllowInsecureRepositories=true|Check-Valid-Until=false", source))

    def test_both_runtime_images_keep_fail_closed_update_and_security_floor(self):
        for name in ("Dockerfile", "Dockerfile.railway"):
            with self.subTest(dockerfile=name):
                source = (ROOT / name).read_text()
                self.assertIn("APT::Update::Error-Mode=any update", source)
                self.assertIn("Acquire::Retries=3", source)
                self.assertIn("Acquire::https::Timeout=30", source)
                self.assertIn(
                    """dpkg --compare-versions "$(dpkg-query -W -f='${Version}' perl-base)" ge '5.38.2-3.2ubuntu0.6'""",
                    source)


if __name__ == "__main__":
    unittest.main()
