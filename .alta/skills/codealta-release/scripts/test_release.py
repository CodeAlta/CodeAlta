"""Regression checks of the release script. Run with python -m unittest discover -s this-folder."""

import unittest
import xml.etree.ElementTree as ET

import release


class PackageInventoryTests(unittest.TestCase):
    def test_every_packable_tool_and_runtime_is_checked(self):
        expected = set()
        for project in (release.ROOT / "src").glob("*/*.csproj"):
            root = ET.parse(project).getroot()
            if root.findtext(".//PackAsTool") != "true" or root.findtext(".//IsPackable") != "true":
                continue
            package = root.findtext(".//PackageId").lower()
            expected.add(package)
            expected.update(
                f"{package}.{runtime.strip()}"
                for runtime in root.findtext(".//RuntimeIdentifiers", "").split(";")
                if runtime.strip()
            )

        actual = release.package_ids()
        self.assertEqual(expected, set(actual))
        self.assertEqual(len(actual), len(set(actual)))


class CiRunTests(unittest.TestCase):
    # The tag of a release is on a commit main ran already: its watch must not take the run of main for the run of the tag.
    MAIN = {"databaseId": 1, "event": "push", "headBranch": "main"}
    TAG = {"databaseId": 2, "event": "push", "headBranch": "5.0.0"}
    PULL = {"databaseId": 3, "event": "pull_request", "headBranch": "main"}

    def test_a_tag_waits_for_its_own_run_while_only_main_ran(self):
        self.assertEqual([], release.push_runs_of_ref([self.MAIN, self.PULL], "5.0.0"))

    def test_a_tag_and_a_branch_take_their_own_run(self):
        runs = [self.TAG, self.MAIN, self.PULL]
        self.assertEqual([self.TAG], release.push_runs_of_ref(runs, "5.0.0"))
        self.assertEqual([self.MAIN], release.push_runs_of_ref(runs, "main"))

    def test_a_commit_id_takes_the_push_runs_of_every_ref(self):
        self.assertEqual([self.TAG, self.MAIN], release.push_runs_of_ref([self.TAG, self.MAIN, self.PULL], "4b3a5bd5d"))


if __name__ == "__main__":
    unittest.main()
