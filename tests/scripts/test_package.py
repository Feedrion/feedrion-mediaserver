"""The checks scripts/package.py makes before building a release.

Run from the repository root: python3 -m unittest discover -s tests/scripts
"""
from __future__ import annotations

import pathlib
import sys
import unittest
from tempfile import TemporaryDirectory

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[2] / "scripts"))

from package import _check_emby_references, _jellyfin_abi  # noqa: E402


def _project(directory: str, references: str) -> pathlib.Path:
    path = pathlib.Path(directory) / "Test.csproj"
    path.write_text(f'<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>{references}</ItemGroup></Project>')
    return path


class EmbyReferences(unittest.TestCase):
    def test_the_attribute_order_does_not_matter(self):
        for major, accepted in [(8, True), (10, False)]:
            for reverse in [False, True]:
                attrs = ['Include="System.Text.Json"', f'Version="{major}.0.0"']
                if reverse:
                    attrs.reverse()
                with self.subTest(major=major, reverse=reverse), TemporaryDirectory() as d:
                    project = _project(d, "<PackageReference " + " ".join(attrs) + " />")
                    if accepted:
                        _check_emby_references(project)
                    else:
                        with self.assertRaises(SystemExit):
                            _check_emby_references(project)

    def test_a_version_child_element_and_a_range_are_read(self):
        with TemporaryDirectory() as d:
            project = _project(d, '<PackageReference Include="System.Text.Json"><Version>10.0.1</Version></PackageReference>')
            with self.assertRaises(SystemExit):
                _check_emby_references(project)
        with TemporaryDirectory() as d:
            _check_emby_references(_project(d, '<PackageReference Include="System.Text.Json" Version="[8.0.6,9.0)" />'))

    def test_a_missing_or_unresolved_reference_is_refused(self):
        for refs in ['', '<PackageReference Include="System.Text.Json" Version="$(StjVersion)" />',
                     '<PackageReference Include="System.Text.Json" Version="8.*" />']:
            with self.subTest(refs=refs), TemporaryDirectory() as d:
                with self.assertRaises(SystemExit):
                    _check_emby_references(_project(d, refs))

    def test_the_resolved_graph_is_checked_too(self):
        with TemporaryDirectory() as d:
            project = _project(d, '<PackageReference Include="System.Text.Json" Version="8.0.6" />')
            (pathlib.Path(d) / "obj").mkdir()
            (pathlib.Path(d) / "obj" / "project.assets.json").write_text(
                '{"libraries": {"System.Text.Json/10.0.0": {}}}')
            with self.assertRaises(SystemExit):
                _check_emby_references(project)

    def test_the_shipped_project_passes(self):
        root = pathlib.Path(__file__).resolve().parents[2]
        _check_emby_references(root / "src/Emby.Plugin.Feedrion/Emby.Plugin.Feedrion.csproj")


class JellyfinAbi(unittest.TestCase):
    def test_controller_and_model_must_agree(self):
        with TemporaryDirectory() as d:
            project = _project(d, '<PackageReference Version="12.3.0" Include="Jellyfin.Controller" />'
                                  '<PackageReference Include="Jellyfin.Model" Version="12.3.0" />')
            self.assertEqual("12.3.0.0", _jellyfin_abi(project))
        with TemporaryDirectory() as d:
            project = _project(d, '<PackageReference Include="Jellyfin.Controller" Version="12.3.0" />'
                                  '<PackageReference Include="Jellyfin.Model" Version="12.2.0" />')
            with self.assertRaises(SystemExit):
                _jellyfin_abi(project)


if __name__ == "__main__":
    unittest.main()
