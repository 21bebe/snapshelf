<p align="center">
  <img src="Assets/AppIcon.png" width="128" alt="Snapshelf" />
</p>

<h1 align="center">Snapshelf</h1>

<p align="center">Windows 11 用のシンプルな写真ビューアー</p>

## 機能

- 写真を縦横比を保ったまま、すき間なく並べて一覧表示
- 日付ごと / まとめない / 名前順で並べ替え
- 左のフォルダー一覧でフォルダーの追加と切り替え（サブフォルダーごとにも切り替えられます）
- ドラッグや Ctrl / Shift + クリックでの複数選択と、まとめてコピー・移動・ごみ箱
- 1 枚表示
  - `←` `→`：前後の写真
  - ホイール：拡大・縮小（拡大中はドラッグで移動）
  - ダブルクリック：拡大 / 元のサイズ
  - `Esc` / 右クリック：一覧に戻る
- サムネイルのサイズ切り替え（小・中・大）
- ダーク / ライト / Windows に合わせる

## 動作環境

- Windows 10 バージョン 2004 以降（Windows 11 推奨）、x64
- [Windows App SDK 2.7 ランタイム](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads)

## ビルド

[.NET 10 SDK](https://dotnet.microsoft.com/) が必要です。

```powershell
dotnet build -c Release
```

`bin\Release\net10.0-windows10.0.22621.0\win-x64\` フォルダーごと好きな場所にコピーして、`Snapshelf.exe` を起動します。

- `dotnet publish` の出力は使えません（画面の定義ファイルが含まれないため）。
- パスが長すぎる場所に置くと起動できません。`%LOCALAPPDATA%\Programs\Snapshelf` などがおすすめです。

## 設定の保存場所

`%LOCALAPPDATA%\Snapshelf\`

## ライセンス

[MIT](LICENSE)
