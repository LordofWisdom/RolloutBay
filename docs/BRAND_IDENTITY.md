# Name and logo

The name is written **RolloutBay**: one word, capital R and B. *Rollout* is the distribution of software, a *bay* is the place where goods
are loaded. The mark shows the same idea: a package goes down the ramp of the letter R.

In one sentence:

- EN: *A new Windows PC, ready for work.*
- TR: *Yeni bilgisayar, işe hazır.*

## Files

They are in `assets/brand`. Do not edit them by hand; the scripts make them again.

| File | Use |
| :--- | :--- |
| `icon.svg`, `icon-256.png` | Program icon, profile picture |
| `icon-small.svg` | 32 pixels and smaller |
| `logo-light.svg`, `logo-dark.svg` | Heading on a light or dark background |
| `mark-mono.svg` | Print in one colour |
| `social-preview.png` | Preview picture for links |

```powershell
node scripts/brand/build-brand.mjs --mark r-ramp --name RolloutBay
node scripts/brand/build-social.mjs
```

Leave free space of at least a quarter of the width around the mark. Do not rotate it, and add no shadow or gradient.

## Colours

| Name | Value | Use |
| :--- | :---: | :--- |
| Ramp blue | `#1D4ED8` | Background of the mark, pictures |
| Package yellow | `#FFB020` | Only the package in the mark |
| Ink | `#0F172A` | Text on a light background |
| Paper | `#F8FAFC` | Text on a dark background |

Yellow on white is hard to see (contrast 1.83), so the package never stands alone on a white background. The colours of the program itself
are separate and live in `ThemePalette`.

## Texts

Say plainly what happens: "Install 6 apps". No superlatives, no exclamation marks, no technical terms where a common word exists. Name the
limits as clearly as the features. The typeface is Segoe UI Variable, and Cascadia Mono for code; both come with Windows.

## Using the name

The [licence](../LICENSE) covers the code, not the name. You may write that something works with RolloutBay. Please give a changed version
its own name and logo, so that people can tell them apart.
