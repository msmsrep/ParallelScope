# フォルダ移動: 一覧のダブルクリック・戻る/進む/上へ・アドレス欄・ツリー選択
$Scenario = @{
    Plus  = $false
    Steps = [ordered]@{
        'フォルダ行のダブルクリックで開く' = {
            Wait-UiFileRows @('Alpha', 'Beta', 'Gamma', 'hidden.txt', 'readme.txt')
            Invoke-UiClick 'Alpha' -Type DataItem -Double
            Wait-UiValue 'AddressTextBox' (Get-FixturePath 'Alpha')
            Wait-UiFileRows @('Sub1', 'alpha1.txt', 'alpha2.md')
        }
        '戻るで元のフォルダへ戻る' = {
            Invoke-UiElement 'BackButton'
            Wait-UiValue 'AddressTextBox' (Get-FixturePath '')
            Wait-UiFileRows @('Alpha', 'Beta', 'Gamma', 'hidden.txt', 'readme.txt')
            Assert-UiTrue (Test-UiElementEnabled 'ForwardButton') '戻ったあと進むが押せません。'
        }
        '進むで再び開く' = {
            Invoke-UiElement 'ForwardButton'
            Wait-UiValue 'AddressTextBox' (Get-FixturePath 'Alpha')
            Wait-UiFileRows @('Sub1', 'alpha1.txt', 'alpha2.md')
        }
        '上へで親フォルダへ移る' = {
            Invoke-UiElement 'UpButton'
            Wait-UiValue 'AddressTextBox' (Get-FixturePath '')
            Wait-UiFileRows @('Alpha', 'Beta', 'Gamma', 'hidden.txt', 'readme.txt')
        }
        'アドレス欄に入力してEnterで移る' = {
            Set-UiValue 'AddressTextBox' (Get-FixturePath 'Beta')
            Send-UiKeys 'enter' -Target 'AddressTextBox'
            Wait-UiFileRows @('beta.csv')
        }
        'ツリーで選んだフォルダを開く' = {
            Invoke-UiElement 'UiTestRoot' -Type TreeItem -Action expand
            Invoke-UiElement 'Gamma' -Type TreeItem -Action select
            Wait-UiValue 'AddressTextBox' (Get-FixturePath 'Gamma')
            Wait-UiFileRows @()
        }
        # 差分が大きい移動では一覧がコレクションごと差し替わり、DataGridがソートを捨てる
        '並べ替えたまま件数の多いフォルダへ移っても並びが保たれる' = {
            $many = Join-Path (Split-Path (Get-FixturePath '') -Parent) 'Many'
            New-Item -ItemType Directory $many -Force | Out-Null
            foreach ($i in 0..299) { Set-Content -Path (Join-Path $many ('f{0:D3}.txt' -f $i)) -Value 'x' -NoNewline }

            Set-UiValue 'AddressTextBox' (Get-FixturePath '')
            Send-UiKeys 'enter' -Target 'AddressTextBox'
            Wait-UiFileRows @('Alpha', 'Beta', 'Gamma', 'hidden.txt', 'readme.txt')
            Invoke-UiClick 'Name' -Type HeaderItem
            Invoke-UiClick 'Name' -Type HeaderItem
            Wait-UiFileRows @('readme.txt', 'hidden.txt', 'Gamma', 'Beta', 'Alpha')

            Set-UiValue 'AddressTextBox' $many
            Send-UiKeys 'enter' -Target 'AddressTextBox'
            $deadline = [DateTime]::Now.AddSeconds(5)
            do {
                $first = @(Get-UiFileRows)[0]
                if ($first -eq 'f299.txt') { break }
                Start-Sleep -Milliseconds 200
            } while ([DateTime]::Now -lt $deadline)
            Assert-UiEqual 'f299.txt' $first '降順のまま並んでいません。'
        }
    }
}
