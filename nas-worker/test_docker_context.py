"""Regression guard for our deliberately explicit, flat Docker build context."""
import shlex
import unittest
from pathlib import Path

class DockerContextTest(unittest.TestCase):
    def test_copy_sources_are_present_and_allowlisted(self):
        base = Path(__file__).resolve().parent
        rules = [line.strip() for line in (base / ".dockerignore").read_text().splitlines()
                 if line.strip() and not line.lstrip().startswith("#")]
        self.assertEqual(rules[0], "**")
        self.assertTrue(all(rule.startswith("!") for rule in rules[1:]))
        permitted = {rule[1:] for rule in rules[1:]}
        sources = set()
        for line in (base / "Dockerfile").read_text().splitlines():
            if line.upper().startswith("COPY "):
                sources.update(word for word in shlex.split(line)[1:-1] if not word.startswith("--"))
        self.assertTrue(sources)
        for source in sources:
            self.assertTrue((base / source).is_file(), source)
            self.assertIn(source, permitted, f"COPY source excluded by .dockerignore: {source}")
        self.assertEqual(permitted, sources | {"Dockerfile"})

    def test_image_modes_are_independent_of_host_checkout(self):
        dockerfile = (Path(__file__).resolve().parent / "Dockerfile").read_text()
        self.assertIn("RUN chmod 0755 /app", dockerfile)
        for line in dockerfile.splitlines():
            if line.upper().startswith("COPY "):
                self.assertIn("--chown=0:0", line)
                self.assertIn("--chmod=0644", line)

if __name__ == "__main__":
    unittest.main()
