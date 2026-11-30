# OSV record fixtures

Records from the public OSV export (`https://storage.googleapis.com/osv-vulnerabilities`), retrieved 2026-10-10. Each
file is one record, reformatted with indentation and otherwise unchanged. The records remain under their sources'
licences; they are test data and are not distributed with the product.

| File | Source database | Licence | Record |
| --- | --- | --- | --- |
| `RUSTSEC-2016-0001.json` | RustSec Advisory Database | CC0 1.0 | https://osv.dev/vulnerability/RUSTSEC-2016-0001 |
| `RUSTSEC-2019-0031.json` | RustSec Advisory Database | CC0 1.0 | https://osv.dev/vulnerability/RUSTSEC-2019-0031 |
| `HSEC-2023-0001.json` | Haskell Security Advisory Database | CC0 1.0 | https://osv.dev/vulnerability/HSEC-2023-0001 |
| `GSD-2022-1000008.json` | Global Security Database | CC0 1.0 | https://osv.dev/vulnerability/GSD-2022-1000008 |
| `MAL-2022-1.json` | OpenSSF Malicious Packages | Apache-2.0 | https://osv.dev/vulnerability/MAL-2022-1 |
| `GHSA-8hmm-4crw-vm2c.json` | GitHub Advisory Database | CC-BY 4.0 | https://osv.dev/vulnerability/GHSA-8hmm-4crw-vm2c |
| `GHSA-227r-jm2g-7cp4.json` | GitHub Advisory Database | CC-BY 4.0 | https://osv.dev/vulnerability/GHSA-227r-jm2g-7cp4 |
| `PYSEC-2012-1.json` | PyPI Advisory Database | CC-BY 4.0 | https://osv.dev/vulnerability/PYSEC-2012-1 |
| `GO-2020-0001.json` | Go Vulnerability Database | CC-BY 4.0 | https://osv.dev/vulnerability/GO-2020-0001 |
| `GHSA-35jh-r3h4-6jhm.json` | GitHub Advisory Database | CC-BY 4.0 | https://osv.dev/vulnerability/GHSA-35jh-r3h4-6jhm |
| `GHSA-jfh8-c2jp-5v3q.json` | GitHub Advisory Database | CC-BY 4.0 | https://osv.dev/vulnerability/GHSA-jfh8-c2jp-5v3q |
| `GHSA-xjqg-9jvg-fgx2.json` | GitHub Advisory Database | CC-BY 4.0 | https://osv.dev/vulnerability/GHSA-xjqg-9jvg-fgx2 |
| `GHSA-vm9r-h74p-hg97.json` | GitHub Advisory Database | CC-BY 4.0 | https://osv.dev/vulnerability/GHSA-vm9r-h74p-hg97 |
| `GHSA-mrrh-fwg8-r2c3.json` | GitHub Advisory Database | CC-BY 4.0 | https://osv.dev/vulnerability/GHSA-mrrh-fwg8-r2c3 |
| `GHSA-qmg3-hpqr-gqvc.json` | GitHub Advisory Database | CC-BY 4.0 | https://osv.dev/vulnerability/GHSA-qmg3-hpqr-gqvc |
| `EEF-CVE-2025-48044.json` | Erlang Ecosystem Foundation | CC-BY 4.0 | https://osv.dev/vulnerability/EEF-CVE-2025-48044 |
| `GHSA-786g-xv8v-9h93.json` | GitHub Advisory Database | CC-BY 4.0 | https://osv.dev/vulnerability/GHSA-786g-xv8v-9h93 |

Expected results asserted by `OsvNormalizationTests`:

| Record | Shape | Expected |
| --- | --- | --- |
| `RUSTSEC-2016-0001` | CVSS 3.0 vector, CVE and GHSA aliases | score 8.1, `High`, basis `CvssV3` |
| `RUSTSEC-2019-0031` | withdrawn | `Withdrawn` set |
| `HSEC-2023-0001` | severity only on the affected entry | score 6.5, `Medium` |
| `GSD-2022-1000008` | no ranges, no severity | `Unknown`, basis `Absent`, source `Gsd` (CC0) |
| `MAL-2022-1` | `malicious-packages-origins`, aliases | `Malware`, source `Mal` (Apache-2.0) |
| `GHSA-sffx-sffx-sffx` (synthetic) | `Packagist:https://packages.drupal.org/8` | ecosystem `Packagist`, suffix kept |
| `GHSA-8hmm-4crw-vm2c` | v3 vector scoring 0.0, v4 vector, publisher `HIGH` | rating `None` with database severity `High` |
| `GHSA-227r-jm2g-7cp4` | mixed-case NuGet names, `MODERATE`, CWE IDs | canonical names lowercase, database severity `Medium` |
| `PYSEC-2012-1` | `GIT` range with `repo` beside an `ECOSYSTEM` range | range types and repository kept |
| `GO-2020-0001` | no severity | `Unknown` |

`EcosystemGateTests` asserts vulnerability verdicts per supported ecosystem with these records: npm `lodash` and
`lodash.template` (GHSA-35jh), crates.io `openssl` (RUSTSEC-2016-0001), PyPI `beaker` (PYSEC-2012-1), Go `gin`
(GO-2020-0001), RubyGems `nokogiri` (GHSA-xjqg), Maven and Gradle `log4j-core` (GHSA-jfh8), NuGet
`Steeltoe.Management.Endpoint` (GHSA-227r), Hex `ash` (EEF-CVE-2025-48044), Pub `jose` (GHSA-vm9r), Hackage `aeson`
(HSEC-2023-0001), Packagist `moodle/moodle` (GHSA-786g, retrieved 2026-11-08) and GitHub Actions `tj-actions/changed-files` and `reviewdog/action-setup` (GHSA-mrrh, GHSA-qmg3).
