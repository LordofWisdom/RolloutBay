# Use of AI tools

*Türkçe özet [aşağıda](#türkçe-özet).*

RolloutBay belongs to **Mustafa Gültekin**, who decides what it does, what is accepted and what is published. A large part of the code,
the tests and the documents was written with AI tools, under that direction. This page says which tools were used and for what, so that
you can judge the project yourself.

## Tools

| Tool | Used for |
| :--- | :--- |
| Claude Code (Anthropic) | Writing and changing code, tests and documents; test runs in Windows Sandbox and in a virtual machine |
| Separate Claude agents | Reviews by an agent that had not written the code, and a mandatory objection before security changes were accepted |
| Gemini (Google) | Review of selected source files: installer parameters, set passwords, update notes |
| Antigravity (Google) | Criticism of the interface and logo drafts, and review of security fixes |

Other models were tried and gave no usable answer. They are not listed as contributors.

## How the results were checked

- A finding of an AI review counted only after it was confirmed in the code. Findings that were wrong were rejected.
- Bugs were fixed with a test that failed first. The whole test suite runs on every change.
- Installing, updating and removing apps was tried with real software in Windows Sandbox and on Windows 10.
  The [test report](docs/TEST_REPORT.md) also says what was **not** tried.
- The owner signs every commit and approves every merge and release. No AI tool can publish on its own.

## Limits

Most reviews were done by models of the same family as the author, so they can share the same blind spots. There was no audit by an
independent security company. Known weaknesses are listed in [SECURITY.md](SECURITY.md).

Outside models received only source files needed for the question: no settings, no app lists and no personal data.

The program itself contains no AI and sends nothing to an AI service.

## Türkçe özet

RolloutBay’in sahibi ve karar vereni **Mustafa Gültekin**’dir. Kodun, testlerin ve belgelerin büyük bölümü onun yönlendirmesiyle yapay
zekâ araçları kullanılarak yazıldı. Geliştirmede Claude Code; incelemede ayrı Claude ajanları, Gemini ve Antigravity kullanıldı. Her bulgu
kodda doğrulandı, hatalar önce başarısız olan bir testle düzeltildi. Commit imzası, birleştirme ve yayın onayı proje sahibine aittir.
Bağımsız bir güvenlik şirketi denetimi yapılmadı. Programın içinde yapay zekâ yoktur.
