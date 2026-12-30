# Contributing

*Türkçe [aşağıda](#türkçe).*

Thank you for helping. You do not need to write code: a clear bug report, a correction of a text or a missing app is useful too.

| You want to… | Do this |
| :--- | :--- |
| Report a bug or suggest something | [Open an issue](https://github.com/LordofWisdom/RolloutBay/issues/new/choose) |
| Add an app to the catalog | Open an issue with its exact WinGet ID (`winget search <name>` shows it) |
| Correct a text or a translation | Send a pull request directly |
| Change how the program works | Open an issue first, so that nobody works for nothing |

## Start with the code

You need Windows 10 or 11 and the .NET 10 SDK.

```powershell
./scripts/check.ps1                         # build, tests and catalog check
dotnet run --project src/RolloutBay.Desktop # start the program
```

[AGENTS.md](AGENTS.md) says what each folder is for. Please try real installations in Windows Sandbox, not on your own computer.

## Before you send a pull request

- `./scripts/check.ps1` passes.
- A bug fix or a new behaviour has a test that failed before the change.
- Every visible text exists in English and Turkish.
- There are no installers, passwords, or names of people or companies, also not in pictures.
- If you changed rights, paths or how programs are started, [the threat model](docs/THREAT_MODEL.md) is updated.

Commit messages start with the kind of change: `feat:`, `fix:`, `sec:`, `docs:`, `test:` or `refactor:`.

By sending a contribution you agree that it is published under the [Apache License 2.0](LICENSE).

## Türkçe

Kod yazmanız gerekmez: açık bir hata bildirimi, metin düzeltmesi veya eksik bir yazılım da işe yarar.

- Hata ve öneriler için [bildirim açın](https://github.com/LordofWisdom/RolloutBay/issues/new/choose). Katalog yazılımı için tam WinGet
  kimliğini yazın.
- Metin düzeltmesini doğrudan gönderebilirsiniz. Programın çalışmasını değiştirecekseniz önce bildirim açın.
- Kod için Windows 10/11 ve .NET 10 SDK yeterlidir. Göndermeden önce `./scripts/check.ps1` hatasız geçmelidir.
- Hata düzeltmesinin veya yeni davranışın, değişiklikten önce başarısız olan bir testi olsun. Görünen her metin iki dilde bulunsun.
- Kurulum dosyası, parola, kişi veya şirket adı eklemeyin; görüntülerde de bulunmasın.
- Gerçek kurulumları kendi bilgisayarınızda değil, Windows Sandbox’ta deneyin.

Gönderdiğiniz katkı [Apache License 2.0](LICENSE) ile yayımlanır.
