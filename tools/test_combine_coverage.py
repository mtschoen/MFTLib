import importlib.util
import json
import tempfile
import unittest
from pathlib import Path

TOOL = Path(__file__).with_name("combine_coverage.py").resolve()
SPECIFICATION = importlib.util.spec_from_file_location("combine_coverage", TOOL)
tool = importlib.util.module_from_spec(SPECIFICATION)
SPECIFICATION.loader.exec_module(tool)

COMMIT = "0123456789abcdef0123456789abcdef01234567"
OTHER_COMMIT = "fedcba9876543210fedcba9876543210fedcba98"
WINDOWS_ROOT = "C:\\work\\repo\\"
LINUX_ROOT = "/work/repo/"
# The checkout root each job records beside commit.txt.
RECORDED_ROOTS = {"windows": "C:\\work\\repo", "linux": "/work/repo"}


def method(lines=None, hits=None, offsets=(10, 20)):
    """A coverlet method: `lines` maps line to hits; `hits` lists the hits of four branches (two jumps, two paths)."""
    branches = []
    for ordinal, count in enumerate(hits or ()):
        branches.append(
            {
                "Line": 3,
                "Offset": offsets[ordinal // 2],
                "EndOffset": offsets[ordinal // 2] + 5,
                "Path": ordinal % 2,
                "Ordinal": ordinal,
                "Hits": count,
            }
        )
    return {
        "Lines": {str(line): count for line, count in (lines or {}).items()},
        "Branches": branches,
    }


def report(root, documents, module="Lib.dll", separator="/"):
    """A coverlet JSON text with `documents` (relative path to class to method name to method) under `root`."""
    return json.dumps(
        {
            module: {
                root + relative.replace("/", separator): classes
                for relative, classes in documents.items()
            }
        }
    )


def write_platform(root, name, text, commit=COMMIT, extra_modules=None):
    """Write one platform's artifact in the layout the nightly uploads."""
    if name == "windows":
        report_path = Path(root, "windows/MFTLib.Tests/coverage.json")
        commit_path = Path(root, "windows/MFTLib.Tests/coverage-report/commit.txt")
    else:
        report_path = Path(root, "linux/managed/coverage.json")
        commit_path = Path(root, "linux/commit.txt")
    for path in (report_path, commit_path):
        path.parent.mkdir(parents=True, exist_ok=True)
    report_path.write_text(text, encoding="utf-8")
    commit_path.write_text(commit + "\n", encoding="utf-8")
    commit_path.with_name("checkout-root.txt").write_text(
        RECORDED_ROOTS[name] + "\n", encoding="utf-8"
    )


def pair(windows_methods, linux_methods, windows_extra=None, linux_extra=None):
    """Windows and Linux documents holding one class with the given methods, plus an unrelated document."""

    def documents(methods, extra):
        found = {
            "A/x.cs": {"A.X": methods},
            "B/y.cs": {"B.Y": {"B.Y::M()": method({5: 1})}},
        }
        found.update(extra or {})
        return found

    return documents(windows_methods, windows_extra), documents(
        linux_methods, linux_extra
    )


class CombineCoverageTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)

    def combined(self, windows, linux, check=False, **kwargs):
        """Combine the two reports; `check` applies the matching limit, which the small statistics fixtures skip."""
        write_platform(
            self.root,
            "windows",
            report(WINDOWS_ROOT, windows, separator="\\", **kwargs),
        )
        write_platform(self.root, "linux", report(LINUX_ROOT, linux, **kwargs))
        if check:
            return tool.combine(self.root / "windows", self.root / "linux")
        loaded = {}
        for name in ("windows", "linux"):
            directory = self.root / name
            loaded[name] = tool.load_platform(
                tool.find_json(directory, name), tool.read_root(directory, name)
            )
        return tool.Combined(loaded["windows"], loaded["linux"])

    def test_the_same_branch_hit_on_both_sides_counts_once(self):
        windows, linux = pair(
            {"M()": method({1: 1}, [1, 0, 0, 0])},
            {"M()": method({1: 1}, [1, 0, 0, 0])},
        )
        result = self.combined(windows, linux)
        self.assertEqual((1, 4), (result.branch_covered, result.branch_total))
        self.assertEqual((2, 2), (result.line_covered, result.line_total))

    def test_different_outcomes_hit_on_each_side_add_up_to_both(self):
        windows, linux = pair(
            {"M()": method({1: 1, 2: 0}, [1, 1, 0, 0])},
            {"M()": method({1: 0, 2: 1}, [0, 0, 1, 1])},
        )
        result = self.combined(windows, linux)
        self.assertEqual((4, 4), (result.branch_covered, result.branch_total))
        self.assertEqual((3, 3), (result.line_covered, result.line_total))
        self.assertEqual((2, 4), result.platform_totals["Windows"][2:])
        self.assertEqual((2, 4), result.platform_totals["Linux"][2:])

    def test_overlapping_outcomes_are_neither_added_nor_maximised(self):
        windows, linux = pair(
            {"M()": method({1: 1}, [1, 1, 0, 0])},
            {"M()": method({1: 1}, [0, 1, 1, 0])},
        )
        result = self.combined(windows, linux)
        self.assertEqual((3, 4), (result.branch_covered, result.branch_total))

    def test_a_line_hit_on_neither_side_stays_uncovered(self):
        windows, linux = pair(
            {"M()": method({1: 0})},
            {"M()": method({1: 0})},
        )
        result = self.combined(windows, linux)
        self.assertEqual((1, 2), (result.line_covered, result.line_total))

    def test_one_sided_files_and_methods_count_with_their_own_hits(self):
        windows, linux = pair(
            {"M()": method({1: 1})},
            {"M()": method({1: 1})},
            windows_extra={"W/only.cs": {"W.O": {"W.O::M()": method({1: 1, 2: 0})}}},
            linux_extra={
                "L/only.cs": {"L.O": {"L.O::M()": method({1: 0}, [0, 1, 0, 0])}}
            },
        )
        result = self.combined(windows, linux)
        self.assertEqual(1, result.only_windows)
        self.assertEqual(1, result.only_linux)
        self.assertEqual(
            (0, 4), (result.only_windows_branches, result.only_linux_branches)
        )
        self.assertEqual((3, 5), (result.line_covered, result.line_total))
        self.assertEqual((1, 4), (result.branch_covered, result.branch_total))

    def test_mismatched_branch_sets_count_separately_and_are_listed(self):
        windows, linux = pair(
            {"M()": method({1: 1}, [1, 1, 0, 0], offsets=(10, 20))},
            {"M()": method({1: 1}, [1, 1, 0, 0], offsets=(10, 24))},
        )
        result = self.combined(windows, linux)
        self.assertEqual(1, len(result.mismatched))
        self.assertEqual((4, 8), (result.branch_covered, result.branch_total))
        listing = "\n".join(result.summary())
        self.assertIn("Methods on both with different branch sets: 1", listing)
        self.assertIn("A/x.cs A.X::M()", listing)
        self.assertIn("Windows 4 branches, Linux 4, shared 2", listing)

    def test_matching_sets_report_no_mismatch(self):
        windows, linux = pair(
            {"M()": method({1: 1}, [1, 0, 0, 0])}, {"M()": method({1: 1}, [0, 1, 0, 0])}
        )
        result = self.combined(windows, linux)
        self.assertEqual([], result.mismatched)
        self.assertIn(
            "Methods on both with different branch sets: 0", result.summary()[-1]
        )

    def test_generated_sources_match_across_build_output_directories(self):
        generated = "A/obj/{}/net10.0/Gen/LibraryImports.g.cs"
        windows, linux = pair(
            {"M()": method({1: 1})},
            {"M()": method({1: 1})},
            windows_extra={
                generated.format("x64/Release"): {
                    "G.W": {"G.W::Call()": method({7: 1, 8: 1})}
                }
            },
            linux_extra={
                generated.format("Release"): {
                    "G.W": {"G.W::Call()": method({7: 0, 8: 0})}
                }
            },
        )
        result = self.combined(windows, linux)
        self.assertEqual((0, 0), (result.only_windows, result.only_linux))
        self.assertEqual((4, 4), (result.line_covered, result.line_total))

    def test_platform_excluded_generated_stubs_combine_without_lowering_coverage_issue_1580(
        self,
    ):
        generated = "/_/A/obj/{}/net10.0/Gen/LibraryImports.g.cs"
        shared = {f"M{index}()": method({1: 1}) for index in range(40)}
        windows, linux = pair(shared, shared)
        windows[generated.format("x64/Release")] = {
            "G.Win": {"G.Win::Call()": method({10: 1, 11: 1})},
            "G.Both": {"G.Both::Call()": method({30: 1})},
        }
        linux[generated.format("Release")] = {
            "G.Posix": {"G.Posix::Call()": method({20: 1})},
            "G.Both": {"G.Both::Call()": method({30: 1})},
        }
        result = self.combined(windows, linux, check=True)
        self.assertEqual((1, 1), (result.only_windows, result.only_linux))
        self.assertEqual((45, 45), (result.line_covered, result.line_total))

    def test_the_same_source_in_three_modules_stays_three_sets_of_lines(self):
        documents = {
            "A/x.cs": {"A.X": {"M()": method({1: 1})}},
            "S/shared.cs": {"S.Shared": {"S::M()": method({1: 1, 2: 0})}},
        }
        modules = {name: documents for name in ("One.dll", "Two.dll", "Three.dll")}
        texts = {}
        for name, root, separator in (
            ("windows", WINDOWS_ROOT, "\\"),
            ("linux", LINUX_ROOT, "/"),
        ):
            texts[name] = json.dumps(
                {
                    module: {
                        root + path.replace("/", separator): classes
                        for path, classes in docs.items()
                    }
                    for module, docs in modules.items()
                }
            )
            write_platform(self.root, name, texts[name])
        result = tool.combine(self.root / "windows", self.root / "linux")
        self.assertEqual((6, 9), (result.line_covered, result.line_total))

    def test_reports_from_different_commits_are_refused(self):
        windows, linux = pair({"M()": method({1: 1})}, {"M()": method({1: 1})})
        write_platform(
            self.root, "windows", report(WINDOWS_ROOT, windows, separator="\\")
        )
        write_platform(
            self.root, "linux", report(LINUX_ROOT, linux), commit=OTHER_COMMIT
        )
        with self.assertRaisesRegex(tool.CombineError, "different commits"):
            tool.combine(self.root / "windows", self.root / "linux")

    def test_missing_unreadable_and_malformed_reports_name_the_file(self):
        windows, linux = pair({"M()": method({1: 1})}, {"M()": method({1: 1})})
        good_windows = report(WINDOWS_ROOT, windows, separator="\\")
        good_linux = report(LINUX_ROOT, linux)
        cases = {
            "missing windows json": ("windows", None, "Windows"),
            "windows not json": ("windows", "{", "coverage.json"),
            "windows empty object": ("windows", "{}", "coverage.json"),
            "windows list": ("windows", "[]", "coverage.json"),
            "linux missing lines": (
                "linux",
                json.dumps(
                    {"M.dll": {LINUX_ROOT + "a.cs": {"C": {"m": {"Branches": []}}}}}
                ),
                "coverage.json",
            ),
            "linux bad hits": (
                "linux",
                json.dumps(
                    {
                        "M.dll": {
                            LINUX_ROOT + "a.cs": {
                                "C": {"m": {"Lines": {"1": "x"}, "Branches": []}}
                            }
                        }
                    }
                ),
                "coverage.json",
            ),
        }
        for label, (platform, content, expected) in cases.items():
            with self.subTest(case=label):
                write_platform(self.root, "windows", good_windows)
                write_platform(self.root, "linux", good_linux)
                path = (
                    self.root / "windows/MFTLib.Tests/coverage.json"
                    if platform == "windows"
                    else self.root / "linux/managed/coverage.json"
                )
                if content is None:
                    path.unlink()
                else:
                    path.write_text(content, encoding="utf-8")
                with self.assertRaisesRegex(tool.CombineError, expected):
                    tool.combine(self.root / "windows", self.root / "linux")

    def test_an_empty_or_undecodable_commit_marker_is_refused(self):
        windows, linux = pair({"M()": method({1: 1})}, {"M()": method({1: 1})})
        self.combined(windows, linux)
        for content in (b"", b"  \n", b"\xff\xfe\x00\xff"):
            with self.subTest(content=content):
                (
                    self.root / "windows/MFTLib.Tests/coverage-report/commit.txt"
                ).write_bytes(content)
                (self.root / "linux/commit.txt").write_bytes(content)
                with self.assertRaisesRegex(tool.CombineError, "commit.txt"):
                    tool.combine(self.root / "windows", self.root / "linux")

    def test_an_undecodable_root_file_is_refused(self):
        windows, linux = pair({"M()": method({1: 1})}, {"M()": method({1: 1})})
        self.combined(windows, linux)
        (self.root / "linux/checkout-root.txt").write_bytes(b"\xff\xfe\x00\xff")
        with self.assertRaisesRegex(tool.CombineError, "checkout-root.txt"):
            tool.combine(self.root / "windows", self.root / "linux")

    def test_the_empty_figure_message_uses_the_plural(self):
        windows = report(
            WINDOWS_ROOT, {"a.cs": {"C": {"m()": method({1: 1})}}}, separator="\\"
        )
        write_platform(self.root, "windows", windows)
        write_platform(
            self.root,
            "linux",
            report(LINUX_ROOT, {"a.cs": {"C": {"m()": method({1: 1})}}}),
        )
        result = tool.combine(self.root / "windows", self.root / "linux")
        with self.assertRaisesRegex(tool.CombineError, "no branches in the combined"):
            result.percent("branch")

    def test_a_missing_commit_marker_is_refused(self):
        windows, linux = pair({"M()": method({1: 1})}, {"M()": method({1: 1})})
        write_platform(
            self.root, "windows", report(WINDOWS_ROOT, windows, separator="\\")
        )
        write_platform(self.root, "linux", report(LINUX_ROOT, linux))
        (self.root / "linux/commit.txt").unlink()
        with self.assertRaisesRegex(tool.CombineError, "Linux: 0 commit.txt"):
            tool.combine(self.root / "windows", self.root / "linux")

    def test_unreachable_branches_are_not_counted(self):
        windows, linux = pair(
            {"M()": method({1: 1}, [1, 0, 0, 0])}, {"M()": method({1: 1}, [1, 0, 0, 0])}
        )
        for documents in (windows, linux):
            documents["A/x.cs"]["A.X"]["M()"]["Branches"][3]["IsReachable"] = False
        result = self.combined(windows, linux)
        self.assertEqual((1, 3), (result.branch_covered, result.branch_total))

    def test_mixed_deterministic_and_absolute_paths_match_one_root(self):
        generated = "/_/A/obj/{}/net10.0/Gen/LibraryImports.g.cs"
        windows, linux = pair(
            {"M()": method({1: 1})},
            {"M()": method({1: 1})},
        )
        windows[generated.format("x64/Release")] = {
            "G.C": {"G.C::Call()": method({7: 1})}
        }
        linux[generated.format("Release")] = {"G.C": {"G.C::Call()": method({7: 0})}}
        # `/_/` documents are relative to the root; so are absolute documents under the recorded root.
        result = self.combined(windows, linux, check=True)
        self.assertEqual((0, 0), (result.only_windows, result.only_linux))
        self.assertEqual((3, 3), (result.line_covered, result.line_total))

    def test_a_document_under_neither_the_recorded_root_nor_the_deterministic_root_is_named(
        self,
    ):
        windows, linux = pair({"M()": method({1: 1})}, {"M()": method({1: 1})})
        windows["Elsewhere/odd.cs"] = {"O.C": {"O.C::M()": method({1: 1})}}
        write_platform(
            self.root, "windows", report(WINDOWS_ROOT, windows, separator="\\")
        )
        stray = json.loads(
            (self.root / "windows/MFTLib.Tests/coverage.json").read_text()
        )
        stray["Lib.dll"]["D:\\other\\odd.cs"] = stray["Lib.dll"].pop(
            WINDOWS_ROOT + "Elsewhere\\odd.cs"
        )
        (self.root / "windows/MFTLib.Tests/coverage.json").write_text(json.dumps(stray))
        write_platform(self.root, "linux", report(LINUX_ROOT, linux))
        (self.root / "windows/MFTLib.Tests/coverage.json").write_text(json.dumps(stray))
        with self.assertRaisesRegex(
            tool.CombineError, r"document D:\\other\\odd.cs .* neither"
        ):
            tool.combine(self.root / "windows", self.root / "linux")

    def test_a_missing_or_wrong_recorded_root_fails_closed(self):
        windows, linux = pair({"M()": method({1: 1})}, {"M()": method({1: 1})})
        self.combined(windows, linux)
        root_file = self.root / "linux/checkout-root.txt"
        root_file.write_text("/not/the/root\n", encoding="utf-8")
        with self.assertRaisesRegex(tool.CombineError, "neither the checkout root"):
            tool.combine(self.root / "windows", self.root / "linux")
        root_file.unlink()
        with self.assertRaisesRegex(tool.CombineError, "checkout-root.txt"):
            tool.combine(self.root / "windows", self.root / "linux")

    def many_methods(self, count, renamed=0, changed=0):
        """`count` methods on both platforms; Linux renames the first `renamed` and shifts the next `changed` branch sets."""

        def methods(platform):
            found = {}
            for index in range(count):
                name = f"M{index}()"
                offsets = (10, 20)
                if platform == "linux" and index < renamed:
                    name = f"Other{index}()"
                elif platform == "linux" and index < renamed + changed:
                    offsets = (10, 24)
                found[name] = method({1: 1}, [1, 1, 0, 0], offsets=offsets)
            return {"A/x.cs": {"A.X": found}}

        return self.combined(methods("windows"), methods("linux"), check=True)

    def test_paths_that_match_nothing_fail_closed_with_the_match_count(self):
        windows = {"A/x.cs": {"A.X": {"M()": method({1: 1})}}}
        linux = {"Z/y.cs": {"A.X": {"M()": method({1: 1})}}}
        with self.assertRaisesRegex(
            tool.CombineError, "only 0 of 1 methods exist on both"
        ):
            self.combined(windows, linux, check=True)

    def test_the_method_match_limit_is_ninety_five_percent(self):
        result = self.many_methods(20, renamed=1)
        self.assertEqual(19, result.methods_on_both)
        with self.assertRaisesRegex(
            tool.CombineError, "only 18 of 20 methods exist on both"
        ):
            self.many_methods(20, renamed=2)

    def test_the_branch_set_match_limit_is_ninety_five_percent(self):
        result = self.many_methods(20, changed=1)
        self.assertEqual(1, len(result.mismatched))
        with self.assertRaisesRegex(
            tool.CombineError, "only 18 of 20 shared methods have the same branches"
        ):
            self.many_methods(20, changed=2)

    def test_percent_refuses_an_empty_figure(self):
        windows = report(
            WINDOWS_ROOT, {"a.cs": {"C": {"m()": method({})}}}, separator="\\"
        )
        linux = report(LINUX_ROOT, {"a.cs": {"C": {"m()": method({})}}})
        write_platform(self.root, "windows", windows)
        write_platform(self.root, "linux", linux)
        result = tool.combine(self.root / "windows", self.root / "linux")
        with self.assertRaisesRegex(tool.CombineError, "no lines"):
            result.percent("line")


if __name__ == "__main__":
    unittest.main()
