import Foundation

@main struct HealthStatusTests {
    static func main() {
        var body: [String: Any] = ["version": 1, "pid": Int32(123), "underlying": "NDXP", "units": "NDX index points",
            "today": "2026-10-19", "days": [["day": "2026-10-16", "state": "ready", "rows": 389]]]
        precondition(EngineHealth.matches(body, pid: 123))
        precondition(!EngineHealth.matches(body, pid: 124))
        var wrong = body; wrong["underlying"] = "SPXW"
        precondition(!EngineHealth.matches(wrong, pid: 123))
        precondition(EngineHealth.text(body).contains("尚未验证实时"))
        body["days"] = [["day": "2026-10-16", "state": "ready", "rows": 389],
            ["day": "2026-10-19", "state": "waiting", "rows": 0, "message": "读取今日已有行情"]]
        precondition(EngineHealth.text(body).contains("追赶今天"), "current-session catch-up must not be hidden by historical cache availability")
        body["days"] = [["day": "2026-10-19", "state": "waiting", "rows": 0, "message": "读取今日已有行情"]]
        precondition(!EngineHealth.text(body).contains("历史轨迹已可用"), "catch-up cannot invent historical cache availability")
        body["days"] = [["day": "2026-10-16", "state": "ready", "rows": 389]]
        body["access"] = ["state": "error"]
        precondition(EngineHealth.text(body).contains("访问验证失败"))
        body["access"] = ["state": "metadata_ready"]
        body["live"] = ["connected": false, "error": "fixture denied"]
        precondition(EngineHealth.text(body).contains("实时连接中断"))
        body["live"] = ["connected": true]
        precondition(EngineHealth.text(body).contains("等待 NDXP"))
        body["days"] = [["day": "2026-10-19", "state": "live", "rows": 2]]
        precondition(EngineHealth.text(body).contains("实时关键位"))
        body["access"] = ["state": "error"]
        precondition(EngineHealth.text(body).contains("实时关键位"), "fresh live data overrides stale metadata probe error")
        body["days"] = [["day": "2026-10-19", "state": "live", "rows": 2], ["day": "2026-10-16", "state": "error", "rows": 0]]
        precondition(EngineHealth.text(body).contains("实时关键位") && EngineHealth.text(body).contains("历史补算"))
        let decoded = try! JSONSerialization.jsonObject(with: JSONSerialization.data(withJSONObject: body)) as! [String: Any]
        precondition(EngineHealth.matches(decoded, pid: 123))
        print("PASS: native health identity and history/live/error priority (13 checks)")
    }
}
