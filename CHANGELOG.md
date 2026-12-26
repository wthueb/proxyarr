# Changelog

## [2.0.0](https://github.com/wthueb/proxyarr/compare/v1.0.2...v2.0.0) (2026-12-26)


### ⚠ BREAKING CHANGES

* sabnzbd hardlink staging

### Features

* sabnzbd hardlink staging ([d998510](https://github.com/wthueb/proxyarr/commit/d99851008a8ccbe7e1f9acea71cd6411a9a3e609))


### Bug Fixes

* **sabnzbd:** don't report paths that have been removed ([1076676](https://github.com/wthueb/proxyarr/commit/1076676ef215aca71e0bda18471f460789db240c))
* **sabnzbd:** remove parent directory for single file imports ([1e4aa4e](https://github.com/wthueb/proxyarr/commit/1e4aa4e1b5c946f1f94f154fa9aba22568bef4c7))
* **sabnzbd:** retry parent directory deletion for a short time period ([0d21cfc](https://github.com/wthueb/proxyarr/commit/0d21cfcdd0649c09ce9110b59bdcf40b6c445881))

## [1.0.2](https://github.com/wthueb/proxyarr/compare/v1.0.1...v1.0.2) (2026-11-23)


### Bug Fixes

* support radarr v7 ([cf04217](https://github.com/wthueb/proxyarr/commit/cf04217f8e306136a430ee19114a549bdaa5ad75))

## [1.0.1](https://github.com/wthueb/proxyarr/compare/v1.0.0...v1.0.1) (2026-09-19)


### Bug Fixes

* support latest sonarr/radarr ([4cca0db](https://github.com/wthueb/proxyarr/commit/4cca0db00c34792e83f51d2e1708020bb94ea82c))

## 1.0.0 (2026-08-14)


### Features

* better configuration layout, API base URLs ([4cc4b3c](https://github.com/wthueb/proxyarr/commit/4cc4b3c28f6660083bd5a635357e95a8f9eb096c))
* qbittorrent, sabnzbd integration ([9799421](https://github.com/wthueb/proxyarr/commit/9799421ef2616e6f7e6abdb8fe82242bc1c687c2))
* remote path mappings from upstream download clients ([590edd1](https://github.com/wthueb/proxyarr/commit/590edd1efb1258c2cf549c490264a054a3108892))


### Bug Fixes

* don't require *arr category to be set ([c335f33](https://github.com/wthueb/proxyarr/commit/c335f33d63fe9d091ef72e782b4ddb86a9fb967d))
* override existing category if it doesn't match dedupe category ([77291db](https://github.com/wthueb/proxyarr/commit/77291db93c2c72f614beb03404f88845ca755c08))
* rewrite host header to upstream host ([15014b0](https://github.com/wthueb/proxyarr/commit/15014b03c1a4ffe0f580061fc5ef3929f8e1cbef))
* sabnzbd queue listing for 4k instances ([1e3746d](https://github.com/wthueb/proxyarr/commit/1e3746d8b1fd03be771ac056aa6c4f1dabadb66b))
