<#
.SYNOPSIS
    주식 담당 에이전트

.DESCRIPTION
    종목 이름이나 종목 코드를 받아 현재 시세를 조회합니다.
    - 시세 옆에 확인한 시각과 출처를 함께 표시합니다.
    - 찾지 못하면 값을 지어내지 않고 "찾지 못했습니다"라고 출력합니다.

.PARAMETER Query
    종목 이름(예: 삼성전자, 현대차) 또는 종목 코드(예: 005930, AAPL)

.EXAMPLE
    .\stock-agent.ps1 "삼성전자"

.EXAMPLE
    .\stock-agent.ps1 "AAPL"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$Query
)

$ErrorActionPreference = 'Stop'
$userAgent = 'Mozilla/5.0 (iPhone; CPU iPhone OS 16_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/16.0 Mobile/15E148 Safari/604.1'
$kstOffset = New-Object TimeSpan(0, 9, 0, 0)

function Show-NotFound {
    param([string]$Reason)
    Write-Output '찾지 못했습니다'
    if ($Reason) { Write-Output "사유: $Reason" }
    exit 1
}

function ConvertTo-Kst {
    param([long]$UnixSeconds)
    return [DateTimeOffset]::FromUnixTimeSeconds($UnixSeconds).ToOffset($kstOffset)
}

function Get-NaverStockCode {
    param([string]$Name)
    foreach ($market in @('KOSPI', 'KOSDAQ')) {
        for ($page = 1; $page -le 3; $page++) {
            $url = "https://m.stock.naver.com/api/stocks/marketValue/$market`?page=$page&pageSize=100"
            try {
                $response = Invoke-WebRequest -Uri $url -Headers @{ 'User-Agent' = $userAgent } -TimeoutSec 20 -UseBasicParsing
                $json = [System.Text.Encoding]::UTF8.GetString($response.RawContentStream.ToArray())
                $data = $json | ConvertFrom-Json
            }
            catch {
                continue
            }

            if (-not $data.stocks) {
                continue
            }

            $hit = @($data.stocks | Where-Object { $_.stockName -eq $Name -and $_.stockEndType -eq 'stock' } | Select-Object -First 1)
            if ($hit.Count -eq 0) {
                $hit = @($data.stocks | Where-Object { $_.stockName -eq $Name } | Select-Object -First 1)
            }
            if ($hit.Count -ge 1) {
                return $hit[0]
            }
            if (@($data.stocks).Count -lt 100) {
                break
            }
        }
    }
    return $null
}

function Get-NaverQuote {
    param([string]$Code)
    $url = "https://polling.finance.naver.com/api/realtime/domestic/stock/$Code"
    try {
        $data = Invoke-RestMethod -Uri $url -Headers @{ 'User-Agent' = $userAgent } -TimeoutSec 20
    }
    catch {
        return $null
    }

    $item = $data.datas | Select-Object -First 1
    if (-not $item) {
        return $null
    }

    $price = 0.0
    $change = 0.0
    $percent = 0.0
    if (-not [double]::TryParse(($item.closePrice -replace ',', ''), [ref]$price)) {
        return $null
    }
    if (-not [double]::TryParse(($item.compareToPreviousClosePrice -replace ',', ''), [ref]$change)) {
        $change = 0.0
    }
    if (-not [double]::TryParse($item.fluctuationsRatio, [ref]$percent)) {
        $percent = 0.0
    }

    $tradeTime = $null
    try {
        $tradeTime = [DateTimeOffset]::Parse($item.localTradedAt)
    }
    catch {
        $tradeTime = $null
    }

    [PSCustomObject]@{
        Name = $item.stockName
        Symbol = $item.itemCode
        Exchange = $item.stockExchangeType.name
        Price = $price
        Change = $change
        Percent = $percent
        TradeTime = $tradeTime
        MarketStatus = $item.marketStatus
        Currency = 'KRW'
        Source = '네이버금융'
        SourceUrl = 'm.stock.naver.com'
    }
}

function Get-YahooQuote {
    param([string]$Query)
    $encoded = [Uri]::EscapeDataString($Query)
    try {
        $search = Invoke-RestMethod -Uri "https://query1.finance.yahoo.com/v1/finance/search?q=$encoded&quotesCount=8&newsCount=0" -Headers @{ 'User-Agent' = $userAgent } -TimeoutSec 20
    }
    catch {
        return $null
    }

    $quote = @($search.quotes | Where-Object { $_.quoteType -eq 'EQUITY' }) | Select-Object -First 1
    if (-not $quote) {
        return $null
    }

    try {
        $chart = Invoke-RestMethod -Uri "https://query1.finance.yahoo.com/v8/finance/chart/$([Uri]::EscapeDataString($quote.symbol))?interval=1m&range=1d&includePrePost=false" -Headers @{ 'User-Agent' = $userAgent } -TimeoutSec 20
    }
    catch {
        return $null
    }

    $result = $chart.chart.result | Select-Object -First 1
    if (-not $result) {
        return $null
    }

    $meta = $result.meta
    $price = $meta.regularMarketPrice
    if ($null -eq $price) {
        $closes = @($result.indicators.quote[0].close | Where-Object { $null -ne $_ })
        if ($closes.Count -eq 0) {
            return $null
        }
        $price = $closes[$closes.Count - 1]
    }
    if ($null -eq $price -or $price -le 0) {
        return $null
    }

    $change = $meta.regularMarketChange
    $percent = $meta.regularMarketChangePercent
    if ($null -eq $change -or $null -eq $percent) {
        $previous = $meta.chartPreviousClose
        if ($null -ne $previous -and $previous -ne 0) {
            $change = $price - $previous
            $percent = ($change / $previous) * 100
        }
    }

    $tradeTime = $null
    if ($null -ne $meta.regularMarketTime) {
        $tradeTime = ConvertTo-Kst -UnixSeconds ([long]$meta.regularMarketTime)
    }

    $isOpen = $false
    try {
        $regular = $meta.currentTradingPeriod.regular
        $openTime = ConvertTo-Kst -UnixSeconds ([long]$regular.start)
        $closeTime = ConvertTo-Kst -UnixSeconds ([long]$regular.end)
        $now = [DateTimeOffset]::UtcNow.ToOffset($kstOffset)
        $isOpen = ($now -ge $openTime) -and ($now -lt $closeTime)
    }
    catch {
        $isOpen = $false
    }

    [PSCustomObject]@{
        Name = if ($quote.longName) { $quote.longName } else { $quote.shortName }
        Symbol = $quote.symbol
        Exchange = $meta.exchangeName
        Price = [double]$price
        Change = if ($null -ne $change) { [double]$change } else { 0.0 }
        Percent = if ($null -ne $percent) { [double]$percent } else { 0.0 }
        TradeTime = $tradeTime
        MarketStatus = if ($isOpen) { 'OPEN' } else { 'CLOSED' }
        Currency = $meta.currency
        Source = 'Yahoo Finance'
        SourceUrl = 'query1.finance.yahoo.com'
    }
}

$name = $Query.Trim()
$quote = $null

if ($name -match '^\d{6}$') {
    $quote = Get-NaverQuote -Code $name
}
elseif ($name -match '^[A-Za-z0-9.\-=^]+$' -and $name.Length -le 12) {
    $quote = Get-YahooQuote -Query $name
}
if (-not $quote) {
    $match = Get-NaverStockCode -Name $name
    if ($match) {
        $quote = Get-NaverQuote -Code $match.itemCode
        if ($quote) {
            $quote.Name = $match.stockName
        }
    }
}
if (-not $quote) {
    Show-NotFound '종목 시세를 찾지 못했습니다.'
}

$now = [DateTimeOffset]::UtcNow.ToOffset($kstOffset)
$isOpen = $quote.MarketStatus -eq 'OPEN'

$priceText = if ([Math]::Truncate($quote.Price) -eq $quote.Price) { $quote.Price.ToString('N0') } else { $quote.Price.ToString('N2') }
$sign = if ($quote.Change -ge 0) { '+' } else { '' }
$changeText = $sign + $quote.Change.ToString('N0')
$percentSign = if ($quote.Percent -ge 0) { '+' } else { '' }
$percentText = $percentSign + $quote.Percent.ToString('0.00') + '%'

Write-Output $quote.Name
Write-Output "종목: $($quote.Symbol) ($($quote.Exchange))"
Write-Output "현재가: $priceText $($quote.Currency)"
Write-Output "전일 대비: $changeText ($percentText)"
if ($isOpen) {
    Write-Output "확인 시각: $($now.ToString('yyyy-MM-dd HH:mm')) KST"
}
elseif ($quote.TradeTime) {
    Write-Output "확인 시각: $($now.ToString('yyyy-MM-dd HH:mm')) KST (장 마감 후 최종 시세, 마지막 체결 $($quote.TradeTime.ToString('yyyy-MM-dd HH:mm')))"
}
else {
    Write-Output "확인 시각: $($now.ToString('yyyy-MM-dd HH:mm')) KST (장 마감 후 최종 시세)"
}
Write-Output "출처: $($quote.Source) ($($quote.SourceUrl))"

exit 0
