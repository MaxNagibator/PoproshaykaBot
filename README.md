# PoproshaykaBot

Чат-бот для Twitch и YouTube с оверлеем OBS для Windows.

[![Latest release](https://img.shields.io/github/v/release/TheVSAKeeper/PoproshaykaBot?style=flat-square&color=2ea043&label=релиз)](https://github.com/TheVSAKeeper/PoproshaykaBot/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/TheVSAKeeper/PoproshaykaBot/total?style=flat-square&color=blue&label=скачиваний)](https://github.com/TheVSAKeeper/PoproshaykaBot/releases)

## Скачать

<table align="center">
  <thead>
    <tr>
      <th align="center">Вариант</th>
      <th align="center">x64</th>
      <th align="center">x86 <sub>(рекомендуется)</sub></th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td align="center">
        <strong>🟢 Portable</strong><br/>
        <sub>не требует .NET</sub>
      </td>
      <td align="center">
        <a href="https://github.com/TheVSAKeeper/PoproshaykaBot/releases/latest"><img src="https://img.shields.io/badge/⬇️_EXE-2ea043?style=for-the-badge" alt="Скачать Portable x64 EXE" /></a>
        <a href="https://github.com/TheVSAKeeper/PoproshaykaBot/releases/latest"><img src="https://img.shields.io/badge/📦_ZIP-2ea043?style=for-the-badge" alt="Скачать Portable x64 ZIP" /></a>
      </td>
      <td align="center">
        <a href="https://github.com/TheVSAKeeper/PoproshaykaBot/releases/latest"><img src="https://img.shields.io/badge/⬇️_EXE-2ea043?style=for-the-badge" alt="Скачать Portable x86 EXE" /></a>
        <a href="https://github.com/TheVSAKeeper/PoproshaykaBot/releases/latest"><img src="https://img.shields.io/badge/📦_ZIP-2ea043?style=for-the-badge" alt="Скачать Portable x86 ZIP" /></a>
      </td>
    </tr>
    <tr>
      <td align="center">
        <strong>🔵 Framework-dependent</strong><br/>
        <sub>нужен <a href="https://dotnet.microsoft.com/download/dotnet/10.0">.NET 10 Desktop Runtime</a></sub>
      </td>
      <td align="center">
        <a href="https://github.com/TheVSAKeeper/PoproshaykaBot/releases/latest"><img src="https://img.shields.io/badge/⬇️_EXE-1f6feb?style=for-the-badge" alt="Скачать Framework-dependent x64 EXE" /></a>
        <a href="https://github.com/TheVSAKeeper/PoproshaykaBot/releases/latest"><img src="https://img.shields.io/badge/📦_ZIP-1f6feb?style=for-the-badge" alt="Скачать Framework-dependent x64 ZIP" /></a>
      </td>
      <td align="center">
        <a href="https://github.com/TheVSAKeeper/PoproshaykaBot/releases/latest"><img src="https://img.shields.io/badge/⬇️_EXE-1f6feb?style=for-the-badge" alt="Скачать Framework-dependent x86 EXE" /></a>
        <a href="https://github.com/TheVSAKeeper/PoproshaykaBot/releases/latest"><img src="https://img.shields.io/badge/📦_ZIP-1f6feb?style=for-the-badge" alt="Скачать Framework-dependent x86 ZIP" /></a>
      </td>
    </tr>
  </tbody>
</table>

## Обновления

Ссылки выше ведут на выпуски `TheVSAKeeper/PoproshaykaBot`. В приложении источник обновлений указан в настройках в поле «Репозиторий (owner/repo)». Если поле пустое, бот проверяет `MaxNagibator/PoproshaykaBot`. Версии в этих репозиториях могут различаться.

Для сборки Framework-dependent нужны .NET 10 Desktop Runtime той же разрядности и отдельное разрешение на автообновление в настройках. В Portable среда выполнения уже включена.

[Что изменилось в каждой версии](CHANGELOG.md)

## Архив WinForms

Классический интерфейс на WinForms перенесён в `classic/PoproshaykaBot.WinForms` (вместе с тестами в `classic/PoproshaykaBot.WinForms.Tests`) и исключён из `PoproshaykaBot.sln`. Основное приложение развивается на WPF (`PoproshaykaBot.Wpf`).

```powershell
dotnet restore classic/PoproshaykaBot.WinForms/PoproshaykaBot.WinForms.csproj --locked-mode
dotnet run --project classic/PoproshaykaBot.WinForms/PoproshaykaBot.WinForms.csproj --no-restore
```
