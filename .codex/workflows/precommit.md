# precommit.md

## English

1. Check `git status --short`.
2. Run the relevant tests.
3. Run `dotnet test FolderDiffIL4DotNet.Tests/FolderDiffIL4DotNet.Tests.csproj --configuration Release --nologo` when possible.
4. Verify docs, changelog, and sample updates.
5. Do not use `git add .` or `git add -A`; add explicit files only.
6. Do not commit secrets.

## 日本語

1. `git status --short` を確認する。
2. 関連するテストを実行する。
3. 可能なら `dotnet test FolderDiffIL4DotNet.Tests/FolderDiffIL4DotNet.Tests.csproj --configuration Release --nologo` を走らせる。
4. ドキュメント、CHANGELOG、サンプル更新を確認する。
5. `git add .` や `git add -A` は使わず、明示的にファイルを追加する。
6. シークレットをコミットしない。
