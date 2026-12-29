param([Parameter(Mandatory = $true)][string]$OutputPath)
$ErrorActionPreference = 'Stop'

$creator = ([string]$env:AFDIAN_USER_ID).Trim()
$token = ([string]$env:AFDIAN_API_TOKEN).Trim()
if (!$creator -or !$token) { throw '请先配置 AFDIAN_USER_ID 和 AFDIAN_API_TOKEN。' }

# 按最近一次发电时间归入北京时间的自然月。接口按首次建立关系排序，需要读取所有页。
$now = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8))
$start = [DateTimeOffset]::new($now.Year, $now.Month, 1, 0, 0, 0, $now.Offset)
$from = $start.ToUnixTimeSeconds()
$until = $start.AddMonths(1).ToUnixTimeSeconds()
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$members = [Collections.Generic.List[object]]::new()
$page = 1
$received = 0

do {
    # 使用爱发电要求的签名格式。请求体、签名和原始响应都不写入日志或公开文件。
    $paramsJson = '{"page":' + $page + '}'
    $ts = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $text = $token + 'params' + $paramsJson + 'ts' + $ts + 'user_id' + $creator
    $sign = [Convert]::ToHexString([Security.Cryptography.MD5]::HashData([Text.Encoding]::UTF8.GetBytes($text))).ToLowerInvariant()
    $body = @{ user_id = $creator; params = $paramsJson; ts = $ts; sign = $sign } | ConvertTo-Json -Compress
    try {
        $result = Invoke-RestMethod -Uri 'https://afdian.com/api/open/query-sponsor' -Method Post -ContentType 'application/json' -Body $body -TimeoutSec 25 -MaximumRedirection 0
    }
    catch {
        throw "爱发电第 $page 页请求失败，保留原名单。"
    }

    $data = $result.data
    if ($result.ec -ne 200 -or $null -eq $data.total_page -or $null -eq $data.total_count) {
        throw "爱发电第 $page 页查询失败，请检查创作者 ID 和 API Token。"
    }
    if ($page -eq 1) {
        $pages = [Math]::Max(1, [int]$data.total_page)
        $expected = [int]$data.total_count
    }
    if ($expected -eq 0 -and !$data.list) { break }
    if ($data.list -isnot [array] -or $data.list.Count -eq 0 -or $expected -ne [int]$data.total_count) {
        throw '名单分页数据不完整，保留原名单。'
    }
    $received += $data.list.Count
    foreach ($item in $data.list) {
        $id = [string]$item.user.user_id
        if (!$id -or $null -eq $item.last_pay_time) { throw '发电者记录不完整，保留原名单。' }
        $paid = [long]$item.last_pay_time
        if ($paid -lt $from -or $paid -ge $until -or !$seen.Add($id)) { continue }
        $name = ([string]$item.user.name).Trim()
        if (!$name) { $name = '匿名发电者' }
        $avatar = [string]$item.user.avatar
        if ($avatar -notmatch '^https://[a-z0-9.-]+\.(afdiancdn|afdian)\.com/') { $avatar = '' }
        $members.Add([ordered]@{ name = $name; avatar = $avatar })
    }
    $page++
} while ($page -le $pages)
if ($received -ne $expected) { throw '爱发电返回的记录数不完整，保留原名单。' }

# 显式列出公开字段，不输出订单、金额、用户 ID 和支付时间。
$feed = [ordered]@{
    month = $start.ToString('yyyy-MM', [Globalization.CultureInfo]::InvariantCulture)
    sponsors = $members.ToArray()
}
$json = ConvertTo-Json -InputObject $feed -Depth 4 -Compress
[IO.File]::WriteAllText($OutputPath, $json, [Text.UTF8Encoding]::new($false))
