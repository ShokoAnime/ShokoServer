# Video Release Grouping, Comparison, and Auto-Management

`VideoReleaseGroupingService` maps a flat list of `VideoLocal_Place` objects into
`VideoReleaseCandidate` buckets. Each bucket represents a set of files estimated
to belong to the same release.

`ReleaseComparisonService` ranks those candidates using a configurable sequential
tie-breaker comparison, determines which is the primary, and identifies redundant
secondaries that are safe to delete.

`ReleaseAutoManagementService` runs at the end of a release search
(`FinalizeReleaseSearchJob`, through `IVideoReleaseService.FireSearchCompleted`)
when `AutoDeleteOnImport` is enabled, and removes files from redundant candidates
automatically when `AllowDeletion` is enabled too.

The grouping is **deterministic** — given the same inputs it always produces the
same buckets — but it is a **heuristic**, not a guaranteed truth. Provider
metadata (when available) is the strongest signal; MediaInfo stream data fills in
the gaps for unrecognized files.

---

## What is a "release"?

A release is a collection of files published together by the same group at roughly
the same time, sharing the same encoding characteristics. All episodes of Doki's
BD encode of Air are one release. The DVD-only episode 13 they also published is a
different release, even though it came from the same group.

---

## Anime scoping

Every grouping/coverage operation (`Group`, `GetOverrides`, `MightHaveMultipleCandidates`,
`GetEpisodeCoverageForAnime`) takes an explicit `animeId` and is scoped to exactly
that one AniDB anime. There is no code path that groups files across series —
callers always already know which series they're working with (the series page,
the auto-management pass for one `AnimeSeries`, etc.) — so the anime ID is always
available to pass in.

This matters because a single file's `StoredReleaseInfo.CrossReferences` can
legitimately span **more than one anime**. A crossover/tie-in episode — e.g. a
Toriko episode that doubles as a One Piece episode, one AniDB Anime/Episode ID
pair per show — is one file with two valid, unrelated cross-references. When
resolving coverage for One Piece, the Toriko-side cross-reference must never
leak in; when resolving coverage for Toriko, the reverse.

`GetEpisodeCoverageForAnime` (and everything built on it — `BuildSignature`,
`MightHaveMultipleCandidates`) enforces this by resolving each cross-reference's
episode via the local `AniDB_Episode` cache and keeping it only when
`episode.AnimeID` matches the anime being grouped for. A cross-reference is
**excluded outright**, not kept with a fallback, when:

- its episode belongs to a different anime, or
- its episode isn't cached locally at all (metadata not yet synced).

The second case is deliberate, not just a missing-data shrug: coverage is only
ever useful once it has a real episode number to compare, rank, or display —
every downstream consumer needs that number anyway — so a cross-reference with
no resolvable number has no legitimate use. Keeping it under a placeholder (e.g.
the raw six-digit AniDB episode ID rendered as if it were an episode number, or
a "trust it belongs" fallback) previously caused a foreign-anime cross-reference
to surface as a candidate for an episode it had nothing to do with, and made an
unrelated correctness bug — comparing coverage against the wrong field entirely
— easy to write and hard to notice. See [Episode coverage](#episode-coverage)
and the [crossover scenario](#crossover-episode-spanning-two-anime--foreign-cross-reference-excluded) below.

---

## Grouping signals

Files are compared on the following signals. The critical distinction is between
**hard separators** (always cause a split, even if one side has no data) and
**soft separators** (only cause a split when *both* sides have a known,
non-default value *and* those values differ).

**Import folder** and **parent directory** are two distinct signals below —
don't conflate them. Import folder is `VideoLocal_Place.ManagedFolderID`, a
library root (e.g. an entire `/anime` mount). Parent directory is the literal
path segment immediately before the filename in `RelativePath` (e.g. `Air/`).
A file's parent directory only coincides with an import folder's root when
the file happens to sit directly at that root with no subfolder — that's an
edge case, not the general rule. Elsewhere in this document, unqualified
"folder"/"directory" always means parent directory; "import folder" is always
spelled out explicitly.

| Signal | Source | Type | Notes |
|--------|--------|------|-------|
| Import folder ID | `VideoLocal_Place.ManagedFolderID` | Hard | Files in different library roots are always separate |
| Parent directory | Path segment before the filename in `RelativePath` | Hard | `Air/` vs `Naruto/` keeps series apart even when every other signal matches |
| Video codec | `MediaInfoUtility.TranslateCodec(videoStream)` → e.g. `H264`, `HEVC`, `AV1` | Hard (when known) | Normalized via the codec ID map; if either file has no codec signal, no conflict |
| Bit depth | `VideoStream.BitDepth` | Hard (when known) | 8-bit vs 10-bit; zero = unknown, never conflicts |
| Standard resolution | `MediaInfoUtility.GetStandardResolution(width, height)` → e.g. `1080p`, `720p` | Hard (when known) | Bucketed, not exact pixels; null = unknown, never conflicts |
| Release group | `StoredReleaseInfo.GroupID` + `.GroupSource` | Soft | Files with no SRI (or no group recorded) are compatible with any group |
| Release source | `StoredReleaseInfo.Source` | Soft | `BluRay`, `Web`, `DVD`, etc.; `Unknown` never conflicts |
| Audio language set | `StoredReleaseInfo.AudioLanguages` (primary); `AudioStream.Language` from MediaInfo (fallback for unrecognized files only) | Soft | Empty list = unknown, never conflicts; non-empty sets must match exactly (sorted) |
| Subtitle language set | `StoredReleaseInfo.SubtitleLanguages` (primary); internal `TextStream.Language` from MediaInfo (fallback for unrecognized files only) | Soft | Same rule |
| Primary audio codec | `MediaInfoUtility.TranslateCodec(first audioStream)` → e.g. `FLAC`, `AAC`, `AC3` | Soft | Null = unknown, never conflicts |
| Container format | `GeneralStream.Format` → e.g. `MATROSKA`, `MPEG-4` | Soft | Null = unknown, never conflicts |

**Version numbers and quality flags are excluded from first-pass grouping.**
A v2 patch of an episode is a correction to the same release, not a distinct
release. `IsCorrupted` and `IsChaptered` are normal per-file variations within a
single release (e.g. one corrupt file in an otherwise clean batch). These fields
only matter during the **collision split** phase described below.

### Language source priority

Language data comes from two sources, applied in strict priority order:

1. **`StoredReleaseInfo.AudioLanguages` / `.SubtitleLanguages`** (AniDB, manually
   curated) — used whenever an SRI record exists for the file, even if the
   language list is empty. An empty SRI language list means "AniDB has no
   language recorded for this file," which is treated as a wildcard, not a
   reason to fall back to MediaInfo.
2. **MediaInfo stream tags** (`AudioStream.Language`, `TextStream.Language`) —
   used only when no SRI record exists (unrecognized files). MediaInfo language
   tags are often missing or inaccurate, so they are never used in preference
   to AniDB data.

### Missing fields are wildcards

A missing or unknown value (null, empty string, zero, `ReleaseSource.Unknown`,
or an empty language list) is treated as a **wildcard**: it is compatible with
any value on the other side. Only when *both* sides supply a known, non-default
value that differs is a conflict declared and a separate candidate created.

This means a file whose AniDB entry lacks a language tag will still join the
release group that has the tag. Likewise, a file with no `StoredReleaseInfo`
at all will join the first compatible bucket in the same parent directory
rather than always forming its own candidate.

### Processing order

SRI-backed files are processed before unrecognised files. This ensures that
complete signals seed the buckets first, and partial-signal files merge into
the best-matching existing bucket rather than creating a new one that a
later complete file cannot join.

---

## Episode collisions and splitting

After the initial fuzzy grouping, each bucket may contain files that cover the
same episode. The grouper applies these checks in order and yields the first one
that applies:

1. **No collision** — each episode is covered by exactly one file → keep together.
2. **Partial collision** — *some* episodes are covered by multiple files but at
   least one episode has only a single file → keep together. This is a
   mixed-patch release: the group corrected a handful of episodes (v2 patches)
   while leaving the rest at v1. Dropping the v1 files would leave those
   unpatched episodes without any file.
3. **All episodes collide, different versions** → split one candidate per
   `StoredReleaseInfo.Version`. This is the "complete v1 and v2 batch" case —
   every episode has a file on both sides, so neither side becomes incomplete
   after the split.
4. **All episodes collide, same version, different quality tier**
   (`IsCorrupted` / `IsChaptered` differ) → split one candidate per quality
   tier so the caller can prefer the better set.
5. **All episodes collide, same version, same quality tier** → keep together
   (ambiguous; for example, a combined-episode file that covers the same episode
   as a single-episode file).

**Full vs. partial collision example:** a group releases 24 episodes where
only episodes 5, 10, and 15 have both v1 and v2 files. Episodes 1–4, 6–9, etc.
have only v1. That is a *partial* collision (step 2) — stay together. If
*all* 24 episodes have both a v1 and a v2 file, that is a *full* collision
(step 3) — split into two candidates.

---

## Aggregate quality fields on a candidate

When `BuildCandidate` assembles a `VideoReleaseCandidate` from its constituent
files it computes each quality field over the whole file set rather than taking
a single representative, because a release commonly contains outlier files (e.g.
a bonus H264 OVA in an otherwise HEVC release).

| Field | Aggregation |
|-------|-------------|
| `VideoCodec`, `Resolution`, `BitDepth`, `AudioCodec`, `Container` | **Majority (mode)** — most common non-null value; null if all are null |
| `AudioStreamCount`, `SubtitleStreamCount` | **Majority** of non-zero values; 0 if all are zero |
| `Source`, `Version` | **Majority** of non-unknown / non-zero values |
| `AudioLanguages`, `SubtitleLanguages` | **Majority language set** — the most common non-empty ordered set |
| `IsCorrupted` | `true` if **any** file is corrupted; otherwise `false` |
| `IsChaptered` | `true` if **any** file has chapters; `false` if any has chapter data but none have chapters; `null` if chapter data is absent for all files |
| `IsCensored` | `true` if **any** file is censored; `false` if any has the flag set to false; `null` if never reported |
| `GroupID`, `GroupName`, `GroupShortName`, `GroupSource` | From the **first SRI-backed file** in the candidate (consistent by definition within a grouped release) |

---

## Candidate and override keys

`VideoReleaseCandidate.Key` and `VideoReleaseOverride.Key` are SHA-256 hex
fingerprints, computed from the same aggregate quality-signal fields listed
above (group, source, languages, codec, resolution, stream counts, flags,
version). They are what the API's `preferredCandidateKey` parameter and the
Mix & Match UI use to identify and select a specific candidate/override within
one series' response — so **uniqueness within that response is the whole
point**, not an incidental property.

**Non-mixed candidates** (`IsMixed == false`, a single homogeneous release, no
gap-fill): the key is intentionally **location/file-independent**. Two pure
candidates with an identical quality profile represent the same *kind* of
release and get the same key even across completely different shows/folders —
this is safe because a pure candidate's composition is fully determined by its
group + quality signals; there's nothing else that could differ.

**Mixed (gap-fill) candidates** (`IsMixed == true`): that assumption breaks
down. A gap-fill composite stitches multiple releases together to reach full
episode coverage, and two *different* stitchings — different underlying files,
assembled from different combinations of releases — can majority-vote to an
identical aggregate profile while covering the same episodes with genuinely
different files. For these, the key additionally folds in the underlying
file/place composition (the same sorted place-ID list `Group()` uses internally
to dedup candidates), so two different mixes can never collide. This was a real
bug: two composites with colliding keys made `preferredCandidateKey` resolve
ambiguously (always to whichever ranked first), silently selecting the wrong
candidate and computing redundancy — and therefore auto-deletion — against the
wrong file set.

**Overrides** (`VideoReleaseOverride.Key`, Mix & Match) are simpler — they're
always single merged-group buckets, never gap-fill composites (`GetOverrides`
skips the version-strategy/gap-fill passes) — so the key always folds in the
file/place composition unconditionally. This exists because overrides have no
other reliable identity: two unnamed/unidentified groups (`GroupID == null`,
common for manually-linked or not-yet-recognised releases) are otherwise
indistinguishable to any consumer, which previously made a second same-shaped
group in the same series either not render or silently overwrite the first
one's selection state in the UI.

---

## Episode coverage

`VideoReleaseCandidate.EpisodeCoverage` is the union of all `(EpisodeType,
EpisodeNumber)` pairs covered by any file in the candidate. It is used by the
comparison system to determine whether one candidate's episodes are a subset of
another's, and is what gets displayed to the user (episode numbers, not AniDB's
internal IDs).

**The tuple holds the per-anime episode *number*, not the global AniDB episode
ID**, and is only ever populated once [anime scoping](#anime-scoping) has
resolved a cross-reference to a real, locally-cached episode — see that section
for what happens to cross-references that don't resolve (excluded, not kept
under a placeholder). `FileSignature.Episodes` (per-file, pre-aggregation) and
`VideoReleaseOverrideFile.Episodes` (Mix & Match) use the same
`(EpisodeType, EpisodeNumber)` shape for the same reason.

Episode identifiers follow the AniDB / Shoko convention: a bare number for normal
episodes (`1`, `12`), and a letter prefix for other types:

| Type | Prefix | Example |
|------|--------|---------|
| Episode | _(none)_ | `1` |
| Special | `S` | `S2` |
| Credits | `C` | `C1` |
| Trailer | `T` | `T1` |
| Parody | `P` | `P1` |
| Other | `O` | `O1` |

`(Special, 1)` and `(Episode, 1)` are distinct keys, so a specials-only release
is never considered to cover a regular-episode release and vice versa. Likewise
`(Episode, 1)` for one anime and `(Episode, 1)` for a different anime are never
compared against each other in the first place — coverage is always computed
for one anime at a time (see [Anime scoping](#anime-scoping)), so there is no
tuple-level way to tell them apart and no need to.

---

## Multiple-releases pre-filters

The paginated "series with multiple releases" list can't afford to run the full
grouper (`Group`) against every series in the library on every request, so it
runs two progressively more expensive, **never under-inclusive** pre-filters
first — each one is allowed to produce false positives (say "maybe" when the
answer is actually "no"), but must never produce a false negative (say "no"
when the full grouper would actually find multiple candidates), or a series
with a genuine choice silently disappears from the list.

1. **`GetAnimeIDsWithMultipleFilesPerEpisode()`** — one pass over
   `CrossRef_File_Episode`, filtered to currently-existing files (orphaned
   cross-references to since-removed files don't count). Returns every anime
   ID where at least one episode has more than one distinct file. This is safe
   because `Group`/gap-fill always collapses a series where every episode has
   exactly one file down to a single candidate — coverable-by-more-than-one-file
   is a hard prerequisite for `Group` ever returning more than one entry.

2. **`MightHaveMultipleCandidates(videos, animeId)`** — for series that pass
   filter 1, a cheap single-pass heuristic over each video's `StoredReleaseInfo`
   that checks group key, source, codec/resolution/bit-depth, per-episode
   version collisions, **and** — this was a real bug, fixed alongside the
   [folder vs. import folder](#grouping-signals) distinction — whether the same
   episode is covered by files living in more than one
   `(ManagedFolderID, ParentDirectory)` partition. That last check matters
   because folder/directory is an *unconditional* hard separator in
   `AreCompatible`: two otherwise-identical copies of the same episode in
   different folders are **always** split into two candidates by the real
   grouper, regardless of how well every other signal matches. Before this was
   checked, a series where two folders held an identical release (e.g. the same
   ToonsHub episode duplicated under an old and a renamed series folder) could
   pass every other check and get reported as "certainly one candidate," even
   though `Group()` would find two — silently dropping the series from the
   paginated list while `GET Series/{id}` (which skips this pre-filter and
   always runs the full grouper) still found it.

Only series that pass *both* pre-filters have the expensive `Group`/rank/
redundancy pipeline run against them at all.

---

## Release comparison and ranking

`ReleaseComparisonService` compares two `VideoReleaseCandidate` objects using a
**sequential tie-breaker** strategy: the first signal in
`ReleaseComparisonPreferences.SignalPriority` where the candidates differ decides
the winner. Later signals are only consulted when all earlier ones are tied.

Under the default `EpisodeTypeScope.KeepTogether`, a structural rule comes first:
a homogeneous candidate (every file from one release group) always ranks above a
gap-fill composite, before any signal is consulted. That rule is reported as
`GroupHomogeneity`, which is skipped if it appears in `SignalPriority`.

Unknown values are handled per kind of signal:

- **Counts, version and bit depth** (`AudioStreams`, `SubtitleStreams`, `Version`,
  `BitDepth`): a zero on either side is a **skip**, and the next signal is tried.
- **Flags** (`Chaptered`, `Censored`, `Creditless`): a null on either side is a
  skip. `Corrupted` is always known.
- **Ordered lists** (`Source`, `Resolution`, `VideoCodec`, `AudioCodec`): a known
  value beats an unknown one, and a value in the list beats one that is not.
  Two values both missing from the list tie.
- **`SubGroup`**: a group in `SubGroupOrder` (by name or short name) beats one
  that is not; an empty list always ties.
- **Languages** (`AudioLanguage`, `SubtitleLanguage`): the first preferred
  language that one candidate has and the other lacks decides; an empty list
  always ties.

### Configurable signals

| `ReleaseSignalType` | Default priority | Logic |
|---------------------|-----------------|-------|
| `Source` | 1 | Index in `SourceOrder`; lower index = better |
| `Corrupted` | 2 | Not corrupt beats corrupt |
| `Resolution` | 3 | Index in `ResolutionOrder` |
| `BitDepth` | 4 | Higher is better when `PreferHigherBitDepth = true` (default) |
| `VideoCodec` | 5 | Index in `VideoCodecOrder` |
| `Chaptered` | 6 | Chaptered beats unchaptered |
| `AudioStreams` | 7 | Higher = better |
| `SubtitleStreams` | 8 | Higher = better |
| `AudioLanguage` | 9 | First language of `AudioLanguageOrder` present on one side only |
| `SubtitleLanguage` | 10 | First language of `SubtitleLanguageOrder` present on one side only |
| `AudioCodec` | 11 | Index in `AudioCodecOrder` |
| `SubGroup` | 12 | Index in `SubGroupOrder` |
| `Version` | 13 | Higher = better |
| `Censored` | 14 | Not censored beats censored |
| `Creditless` | not in the default list | Creditless beats not creditless |

Default ordered preference lists (first = most preferred):

- **Source**: `BluRay, DVD, TV, Web, Unknown` (an unknown source loses to any known one)
- **Resolution**: `2160p, 1440p, 1080p, 720p, 480p`
- **VideoCodec**: `HEVC, H264, AV1, MPEG4, VC1, MPEG2`
- **AudioCodec**: `FLAC, DCA, AAC, AC3, MP3`
- **AudioLanguage**, **SubtitleLanguage** and **SubGroup**: _(empty, so these
  comparisons always tie unless configured)_

### Redundancy and deletion

A secondary candidate C is **redundant** (eligible for deletion) when:

- The primary P ranks higher than C, **and**
- `C.EpisodeCoverage ⊆ P.EpisodeCoverage` — P already covers every episode C covers.

A secondary candidate that ranks lower but covers episodes the primary does not
is **not** redundant — the primary is incomplete relative to that candidate. This
handles airing series naturally without any end-date guard:

- 1080p has eps 1–6, 720p has eps 1–6 → 720p is redundant (fully covered).
- 1080p has eps 1–4, 720p has eps 1–6 → 720p is **not** redundant (1080p still
  missing eps 5–6). When eps 5 and 6 arrive for 1080p, the coverage check will
  pass and 720p becomes redundant.

### `AutoDeleteOnImport` and `AllowDeletion`

By default `AutoDeleteOnImport = false`, and nothing runs after a release search;
the check can still be run through the API. With it on, the check runs at the end
of every release search.

By default `AllowDeletion = false`. In this mode the service logs which candidates
(or files) it would delete but removes nothing. Set `AllowDeletion = true` to enable
actual file removal. Deletion removes each redundant file from disk, with its
external subtitles and the folders it leaves empty, then its record. A file that
cannot be deleted, such as on a read-only file system, keeps its record, and the
run goes on with the next one.

### `PerFileDeletionForAiringSeries`

Default: `true`.

For **completed series** the whole-candidate rule is always sufficient: once a
preferred release has caught up with every episode, every lower-ranked candidate
whose coverage is a subset is fully redundant and can be deleted as a unit.

For **airing series** a secondary candidate may be only *partially* covered —
the preferred release has files for eps 1–8 while the secondary has eps 1–10.
Deleting the entire secondary would remove eps 9 and 10, which nothing else covers.

When `PerFileDeletionForAiringSeries = true` and the series is still airing
(`AniDB_Anime.EndDate` is null or in the future), redundancy is evaluated
**per file** instead of per candidate:

- Each file in a secondary candidate is checked individually.
- A file is redundant if its own episode coverage (from its SRI cross-references)
  is a subset of the primary's episode coverage.
- Only redundant files are deleted; non-redundant files in the same candidate
  (covering episodes the primary has not yet reached) are retained.
- A file with no SRI record (unknown episode coverage) is always retained.

When the setting is `false`, or when the series is complete, the whole-candidate
rule applies regardless.

### `EpisodeTypeScope`

`KeepTogether` (default): coverage is measured holistically across all episode
types. A specials-only candidate is never superseded by a regular-episode candidate.

`BestPerType`: coverage and quality are evaluated per episode type, so the
system can choose different primaries for regular episodes and specials. The
signals are compared for each episode type both candidates have files of, in
ascending type order (regular episodes first), before the aggregate comparison;
`SubGroup` and `Version` have no per-type view and are compared on the aggregate
only. The homogeneity rule above does not apply under this scope.

---

## Scenarios

### Standard release — same group, source, directory

> Doki's BD encode of 30-sai no Hoken Taiiku (12 episodes, all in the same parent directory)

All 12 files share `GroupID=584 / GroupSource=AniDB / Source=BluRay / Audio=ja / Sub=en / 1080p Hi10P FLAC / Matroska` and the same parent directory. They produce **one candidate**.

---

### v1 / v2 patches stay together

> Air episodes: most are v1, episodes 3 and 7 are v2

```
Air/[Doki] Air - 01 (1280x720 Hi10P BD FLAC) [77D45BED].mkv   ← ep 1,  Version 1
Air/[Doki] Air - 03v2 (1280x720 Hi10P BD FLAC) [96E5D20E].mkv  ← ep 3,  Version 2
Air/[Doki] Air - 07v2 (1280x720 Hi10P BD FLAC) [88DFF7DA].mkv  ← ep 7,  Version 2
```

Each file covers a different episode (1, 3, 7), so there is no collision. All
three land in the **same candidate**. The `v2` suffix changes
`StoredReleaseInfo.Version`, but that field is not part of the grouping key.

---

### Complete v1 and v2 batches → two candidates

> The same group re-releases all episodes with a full v2 encode; the user keeps both

```
Air/[Doki] Air - 01v1.mkv   ← ep 1, Version 1  ┐
Air/[Doki] Air - 02v1.mkv   ← ep 2, Version 1  ├ candidate A (v1)
Air/[Doki] Air - 03v1.mkv   ← ep 3, Version 1  ┘
Air/[Doki] Air - 01v2.mkv   ← ep 1, Version 2  ┐
Air/[Doki] Air - 02v2.mkv   ← ep 2, Version 2  ├ candidate B (v2)
Air/[Doki] Air - 03v2.mkv   ← ep 3, Version 2  ┘
```

Every episode (1, 2, 3) is covered by both a v1 and a v2 file — a **complete
collision**. This signals two parallel releases rather than an in-progress patch
series, so the bucket is split into one candidate per version. The comparison
service will rank B higher (higher version wins by default) and mark A as
redundant if it is fully covered.

---

### Specials alongside normal episodes — no collision

> A release that bundles episode 1, episode 2, and special 1 together

```
Air/[Doki] Air - 01 (BD FLAC).mkv     ← ep 1  ┐
Air/[Doki] Air - 02 (BD FLAC).mkv     ← ep 2  ├ one candidate
Air/[Doki] Air - S01 (BD FLAC).mkv    ← S1    ┘
```

Episode identifiers are `(type, number)` pairs: `(Episode, 1)` and `(Special, 1)` are
distinct, so special 1 does not collide with episode 1. All three files belong to
the same candidate.

The episode identifier format mirrors the AniDB convention used throughout Shoko:
a bare number for normal episodes (`1`, `12`), and a letter prefix for other types
(`S1` = special 1, `C2` = credits 2, `T1` = trailer 1, `P1` = parody 1, `O1` = other 1).

---

### Same group, different source → two candidates

> Air also has a DVD-only episode 13 from the same Doki group

```
Air/[Doki] Air - 01  (1280x720 Hi10P BD FLAC) ...  ← Source = BluRay  ┐ candidate A
Air/[Doki] Air - 12  (1280x720 Hi10P BD FLAC) ...  ← Source = BluRay  ┘
Air/[Doki] Air - 13  (720x480 h264 DVD AC3)   ...  ← Source = DVD       candidate B
```

`Source` is part of the key, so the DVD episode is always its own candidate.

---

### Different series directories → two candidates

> SubsPlease releasing both One Piece and Naruto

```
One Piece/[SubsPlease] One Piece - 01 [1080p].mkv   ┐ candidate A
One Piece/[SubsPlease] One Piece - 02 [1080p].mkv   ┘
Naruto/[SubsPlease] Naruto - 01 [1080p].mkv          candidate B
```

Even though every other signal (group, source, languages, codec) matches, the
different parent directory means two candidates.

---

### Different groups in the same directory → two candidates

> Both Doki and Coalgirls have BD encodes of Clannad in the same directory

```
Clannad/[Doki]      Clannad - 01 (BD 1080p FLAC) ...   candidate A
Clannad/[Coalgirls] Clannad - 01 (1920x1080 Hi10P BD FLAC) ...  candidate B
```

`GroupID` differs, so they are separate.

---

### Missing language tag on one file — merges into the group

> Steins;Gate BD rip by FFF: episode 01 and 03 have `ja` in their SRI, but episode 02 was submitted with no language recorded

```
Steins Gate/[FFF] Steins Gate - 01 (BD FLAC) [AAA].mkv  ← AudioLangs=[ja]  ┐
Steins Gate/[FFF] Steins Gate - 02 (BD FLAC) [BBB].mkv  ← AudioLangs=[]    ├ one candidate
Steins Gate/[FFF] Steins Gate - 03 (BD FLAC) [CCC].mkv  ← AudioLangs=[ja]  ┘
```

Episode 02's empty language list is a wildcard — it does not conflict with `[ja]`.
All three files land in the same candidate.

---

### Corrupt file is the only option — included in the release

> Air ep 2 was marked corrupt by AniDB; the user has no other copy

```
Air/[Doki] Air - 01.mkv     ← ep 1, not corrupt  ┐
Air/[Doki] Air - 02.mkv     ← ep 2, corrupt       ├ one candidate  IsCorrupted=true
Air/[Doki] Air - 03.mkv     ← ep 3, not corrupt  ┘
```

Each episode is covered by exactly one file, so there is no collision. Mixed quality
flags within a single release are normal — only when there is an alternative (all
episodes collide) does the quality tier matter. The corrupt ep 2 file stays in the
candidate and sets `IsCorrupted=true` on the aggregate via "any true" semantics.

---

### Quality-tier split on full collision (same version, corrupt vs clean)

> The user somehow has two complete copies of a batch — one clean, one corrupt — all at the same version number

```
Air/[Doki] Air - 01.mkv         ← ep 1, v1, clean  ┐
Air/[Doki] Air - 02.mkv         ← ep 2, v1, clean  ├ candidate A  IsCorrupted=false
Air/[Doki] Air - 03.mkv         ← ep 3, v1, clean  ┘
Air/[Doki] Air - 01 [bad].mkv   ← ep 1, v1, corrupt ┐
Air/[Doki] Air - 02 [bad].mkv   ← ep 2, v1, corrupt ├ candidate B  IsCorrupted=true
Air/[Doki] Air - 03 [bad].mkv   ← ep 3, v1, corrupt ┘
```

Every episode has two files at the same version, but the files differ on quality.
The grouper falls through to a **quality-tier split**: one candidate for the clean
set, one for the corrupt set. The comparison service will rank A higher
(`Corrupted` signal: clean beats corrupt) and mark B as redundant.

The quality tier is determined by `(IsCorrupted, IsChaptered)`. If both signals
agree between the colliding files, the split is skipped and everything is kept
together (ambiguous — e.g. a combined-episode file covering the same episode as a
single-episode file).

---

### 1080p and 720p from the same group — airing series

> A series is still airing; the user has both 1080p and 720p batches through episode 4 out of 12

```
Show/[Group] Show - 01 [1080p].mkv  ← ep 1  ┐
Show/[Group] Show - 02 [1080p].mkv  ← ep 2  ├ candidate A  Resolution=1080p
Show/[Group] Show - 03 [1080p].mkv  ← ep 3  │
Show/[Group] Show - 04 [1080p].mkv  ← ep 4  ┘
Show/[Group] Show - 01 [720p].mkv   ← ep 1  ┐
Show/[Group] Show - 02 [720p].mkv   ← ep 2  ├ candidate B  Resolution=720p
Show/[Group] Show - 03 [720p].mkv   ← ep 3  │
Show/[Group] Show - 04 [720p].mkv   ← ep 4  ┘
```

Resolution is a hard separator, so A and B are two candidates regardless of source
or version. The comparison service ranks A higher (1080p > 720p). Both cover the
same four episodes so `B.EpisodeCoverage ⊆ A.EpisodeCoverage` is true → B is
redundant and can be deleted when `AllowDeletion = true`.

When ep 5 arrives for both, the check is run again: 1080p still fully covers 720p
→ B remains redundant. If ep 5 arrives only in 720p, 1080p's coverage is now
missing ep 5, so `B.EpisodeCoverage ⊄ A.EpisodeCoverage` and B is no longer
redundant until 1080p catches up.

---

### Multiple groups, airing series — per-file deletion

> Three groups are releasing the same show. Group A (HEVC) is preferred but is
> two episodes behind Group C (H264). Group B has one episode and ranks below A.

```
show/[a] ep01 hevc gerdub.mkv   ← ep 1, HEVC, German dub  ┐ candidate A
show/[a] ep02 hevc gersub.mkv   ← ep 2, HEVC, German sub  ┘
show/[b] ep01 h264 gersub.mkv   ← ep 1, H264, German sub    candidate B
show/[c] ep01 h264 engsub.mkv   ← ep 1, H264, English sub ┐
show/[c] ep02 h264 engsub.mkv   ← ep 2, H264, English sub ├ candidate C
show/[c] ep03 h264 engsub.mkv   ← ep 3, H264, English sub ┘
```

Grouping creates three candidates (different groups / codecs / language sets).
The comparison service (with default `VideoCodecOrder = [HEVC, H264, ...]`) ranks
A first. Series is still airing and `PerFileDeletionForAiringSeries = true`:

| File | File episode coverage | ⊆ A's coverage {1,2}? | Action |
|------|-----------------------|------------------------|--------|
| B ep1 | {1} | yes | **delete** |
| C ep1 | {1} | yes | **delete** |
| C ep2 | {2} | yes | **delete** |
| C ep3 | {3} | no  | **keep** |

Result:

```
show/[a] ep01 hevc gerdub.mkv   ← kept (primary)
show/[a] ep02 hevc gersub.mkv   ← kept (primary)
show/[c] ep03 h264 engsub.mkv   ← kept (not yet covered by A)
```

When ep 3 arrives for Group A, `CheckAndAutoManage` runs again: A now covers
{1,2,3} and C ep3's coverage {3} ⊆ {1,2,3} → C ep3 is deleted.

---

### Unrecognized file, same MediaInfo — merges into SRI-backed group

> Air BD rip by Doki: episodes 01–02 are in AniDB, episode 03 is not

```
Air/[Doki] Air - 01 (1280x720 Hi10P BD FLAC).mkv  ← has SRI, GroupID=584  ┐
Air/[Doki] Air - 02 (1280x720 Hi10P BD FLAC).mkv  ← has SRI, GroupID=584  ├ one candidate
Air/[Doki] Air - 03 (1280x720 Hi10P BD FLAC).mkv  ← no SRI                ┘
HasReleaseInfo = false  (not every file has SRI)
GroupShortName = "Doki" (from the SRI-backed representative)
```

Episode 03 has no group info, but its codec and resolution match the existing
Doki bucket. A missing group field is a wildcard, so it joins the bucket.
`HasReleaseInfo` becomes `false` because not every file has an SRI record.

---

### Unrecognized file, different codec — stays separate

> The same parent directory contains a recognised H264 release and an unrecognised HEVC file

```
Show/[Group] Show - 01 (h264).mkv  ← SRI, H264  ┐ candidate A (H264)
Show/[Group] Show - 02 (h264).mkv  ← SRI, H264  ┘
Show/[Group] Show - 03 (hevc).mkv  ← no SRI, HEVC  candidate B (HEVC)
```

Codec is a hard separator when both values are present. Even though the HEVC
file has no group info (which would normally be a wildcard), the codec conflict
with the existing bucket means a new bucket is created.

---

### Unrecognized files — MediaInfo fallback

> A directory of files that were never submitted to AniDB

When there is no `StoredReleaseInfo`, group and source are treated as empty
strings and language is read from the MediaInfo streams. Files in the same
parent directory with the same codec / resolution / audio codec are still
grouped together:

```
Unknown Show/episode01.mkv   (AVC 1080p 10-bit FLAC Matroska)  ┐
Unknown Show/episode02.mkv   (AVC 1080p 10-bit FLAC Matroska)  ├ one candidate
Unknown Show/episode03.mkv   (AVC 1080p 10-bit FLAC Matroska)  ┘
HasReleaseInfo = false
```

---

### Mixed codec directory — two unrecognized candidates

> A directory that contains files from two different encode tools

```
Mixed/[OldGroup] Show - 01 [h264].mkv   (AVC)    candidate A
Mixed/[NewGroup] Show - 01 [hevc].mkv   (HEVC)   candidate B
```

Even without provider metadata, the codec difference splits them.

---

### Partially recognized directory — merges into one candidate

> A group whose episode 03 was never submitted to AniDB, so only episodes 01–02 have a StoredReleaseInfo

```
Show/[FFF] Show - 01 (BD 1080p FLAC) [AAA].mkv  ← has SRI  ┐
Show/[FFF] Show - 02 (BD 1080p FLAC) [BBB].mkv  ← has SRI  ├ one candidate  HasReleaseInfo = false
Show/[FFF] Show - 03 (BD 1080p FLAC) [CCC].mkv  ← no SRI   ┘
```

When codec, resolution, audio codec, and container all match, the unrecognized
file's empty group key is a wildcard and it merges into the SRI-backed bucket.
`HasReleaseInfo` is `false` because not every file has an SRI record, but the
group metadata fields (`GroupName`, etc.) are populated from the first SRI-backed
file.

---

### Different import folders

> The same file physically duplicated across two library roots

Files in different `ManagedFolderID` values are **always** separate candidates,
even when every other signal (including the relative path) is identical.

---

### Different resolutions from the same group

> HorribleSubs releasing both 1080p and 720p batches

```
SAO/[HorribleSubs] SAO - 01 [1080p].mkv  → 1080p candidate
SAO/[HorribleSubs] SAO - 01 [720p].mkv   → 720p  candidate
```

Resolution is bucketed (via `MediaInfoUtility.GetStandardResolution`) and
included in the key.

---

### Crossover episode spanning two anime — foreign cross-reference excluded

> A Toriko episode that's also a One Piece tie-in: one file, two AniDB
> Anime/Episode ID pairs

```
Toriko - E001E492 - Landing, Gourmet Island! / The Strongest Tag-Team!.mp4
  CrossReferences: [ (Toriko, ep 1), (One Piece, ep 492) ]
```

When grouping **One Piece**, `GetEpisodeCoverageForAnime` resolves this file's
cross-references and keeps only the one whose episode's `AnimeID` matches One
Piece — the file contributes `(Episode, 492)` and nothing else. The Toriko-side
cross-reference is dropped entirely, not merged or aliased. Symmetrically,
grouping **Toriko** would keep only `(Episode, 1)` from the same file.

This matters even when the two anime's episode numbers happen to collide (e.g.
if Toriko's episode 1 and some other One Piece episode were both numbered `1`):
without anime scoping, resolving the file for One Piece would produce a display
key indistinguishable from One Piece's own episode 1, and the crossover file
would show up as a file option for an episode it has nothing to do with. See
[Anime scoping](#anime-scoping).

---

## `HasReleaseInfo`

`VideoReleaseCandidate.HasReleaseInfo` is `true` only when **every** file in the
candidate has a `StoredReleaseInfo` record. A single unrecognized file in a
group is enough to set it to `false` for that candidate.

The group identity fields (`GroupID`, `GroupName`, `GroupShortName`, `GroupSource`)
are populated from the **first SRI-backed file** in the candidate, or are
`null`/default when no file has an SRI record. Quality fields use majority voting
(see [Aggregate quality fields](#aggregate-quality-fields-on-a-candidate)).

---

## API

### Grouping service

Every method takes `animeId` explicitly — see [Anime scoping](#anime-scoping).

```csharp
// Standard path — resolves from repositories internally
IReadOnlyList<VideoReleaseCandidate> Group(IEnumerable<VideoLocal_Place> places, int animeId);

// Pre-resolved path — useful when data is already loaded (e.g. in tests)
IReadOnlyList<VideoReleaseCandidate> Group(IEnumerable<ResolvedVideoPlace> resolved, int animeId);

// Mix & Match data source — same FuzzyGroup + same-group-merge passes as Group(),
// but without the coverage filter or version-strategy/gap-fill split. One entry
// per merged release-group bucket, including partial-coverage groups Group()
// would exclude.
IReadOnlyList<VideoReleaseOverride> GetOverrides(IEnumerable<VideoLocal_Place> places, int animeId);
IReadOnlyList<VideoReleaseOverride> GetOverrides(IEnumerable<ResolvedVideoPlace> resolved, int animeId);

// See "Episode coverage" — excludes cross-references to a different anime, and
// cross-references whose episode isn't cached locally, rather than falling back
// to a placeholder.
IReadOnlySet<(EpisodeType, int)> GetEpisodeCoverageForAnime(VideoLocal video, int animeId);

// See "Multiple-releases pre-filters".
bool MightHaveMultipleCandidates(IEnumerable<VideoLocal> videos, int animeId);
IReadOnlySet<int> GetAnimeIDsWithMultipleFilesPerEpisode();
```

`ResolvedVideoPlace` is a plain record:

```csharp
record ResolvedVideoPlace(VideoLocal_Place Place, VideoLocal Video, StoredReleaseInfo? ReleaseInfo);
```

### Comparison service

```csharp
// -1 = a wins, 0 = tied, 1 = b wins
int Compare(VideoReleaseCandidate a, VideoReleaseCandidate b);

// Best-first; stable on ties (input order preserved)
IReadOnlyList<VideoReleaseCandidate> Rank(IEnumerable<VideoReleaseCandidate> candidates);

// Returns the subset of primary.EpisodeCoverage it is trusted to use for automatic
// redundancy ("trumping" other candidates) — empty if the primary is a mixed/gap-fill
// composite, is missing release info, is corrupted, or internally disagrees on
// chapter/censor/creditless status (evaluated per EpisodeType under BestPerType scope).
IReadOnlySet<(EpisodeType, int)> GetEligiblePrimaryCoverage(VideoReleaseCandidate primary);

// Returns the candidates (excluding the primary) whose EpisodeCoverage ⊆ primaryCoverage.
// Callers pass GetEligiblePrimaryCoverage(ranked[0]) for automatic/batch deletion, or a
// selected candidate's raw EpisodeCoverage for an interactive, ungated preview.
IReadOnlyList<VideoReleaseCandidate> GetRedundantCandidates(
    IReadOnlySet<(EpisodeType, int)> primaryCoverage, IReadOnlyList<VideoReleaseCandidate> candidates);

// Like Compare, but also returns which signal decided the outcome and the display
// values on both sides, for use in UI explanations.
CompareDecision CompareWithDecision(VideoReleaseCandidate a, VideoReleaseCandidate b);

record CompareDecision(
    int Result,
    ReleaseSignalType? DecidingSignal,
    EpisodeType? DecidingType, // the episode type that decided, under BestPerType
    string? PrimaryValue,      // winner's value for the deciding signal
    string? RunnerUpValue);    // loser's value for the deciding signal
```

### HTTP endpoint

```
GET /api/v3/Episode/{episodeID}/PrimaryRelease
```

Groups all files for the episode's series (`Group(places, series.AniDB_ID)`),
filters to candidates that cover the given episode by matching
`(anidbEpisode.EpisodeType, anidbEpisode.EpisodeNumber)` against
`EpisodeCoverage`, ranks them, and returns the primary with a human-readable
explanation. (Matching on `EpisodeNumber` — not the episode's own AniDB ID — is
required precisely because `EpisodeCoverage` holds numbers now; see
[Episode coverage](#episode-coverage).)

**Response (`200 OK`):**

| Field | Description |
|-------|-------------|
| `CandidateCount` | Number of candidates covering this episode |
| `Primary` | `ReleaseCandidateSummary`: key quality fields of the winning candidate |
| `Reason` | `"OnlyRelease"` or `"Ranked"` |
| `DecidingSignal` | Name of the signal that broke the tie; null when `Reason` is `OnlyRelease` or all signals tied |
| `PrimaryValue` | Winner's value for `DecidingSignal` (e.g. `"BluRay"`, `"1080p"`) |
| `RunnerUpValue` | Runner-up's value for `DecidingSignal` |

`ReleaseCandidateSummary` includes: `Key`, `GroupName`, `GroupShortName`,
`Source`, `Resolution`, `VideoCodec`, `BitDepth`, `AudioCodec`,
`AudioStreamCount`, `SubtitleStreamCount`, `IsChaptered`, `IsCorrupted`,
`IsCensored`, `Version`, `FileCount`, `EpisodeCoverage` (Shoko string format),
`AudioLanguages`, `SubtitleLanguages`.

Returns **404** when no release covers the episode.
