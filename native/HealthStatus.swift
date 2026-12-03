import Foundation

enum EngineHealth {
    static func matches(_ body: [String: Any], pid: Int32) -> Bool {
        body["pid"] as? Int32 == pid && body["version"] as? Int == 1
            && body["underlying"] as? String == "NDXP" && body["units"] as? String == "NDX index points"
    }

    static func text(_ body: [String: Any]) -> String {
        let days = body["days"] as? [[String: Any]] ?? []
        let today = body["today"] as? String ?? ""
        let cached = days.contains { ($0["rows"] as? Int ?? 0) > 0 && $0["day"] as? String != today }
        let suffix = cached ? "\n历史缓存可用；实时状态单独验证。" : ""
        let live = body["live"] as? [String: Any]
        if let live = live, live["connected"] as? Bool != true,
           let error = live["error"] as? String, !error.isEmpty {
            return "NDXP 实时连接中断，正在重连。" + suffix
        }
        let receivedLive = live?["connected"] as? Bool == true && days.contains {
            $0["day"] as? String == today && $0["state"] as? String == "live" && ($0["rows"] as? Int ?? 0) > 0
        }
        if receivedLive {
            let warning = days.contains { $0["state"] as? String == "error" } ? "\n部分历史补算未完成。" : "\n在 ATAS 添加 CR NQ option key levels。"
            return "已收到 NDXP 实时关键位 · 127.0.0.1:47616" + warning
        }
        if (body["access"] as? [String: Any])?["state"] as? String == "error" {
            return "OPRA 访问验证失败，请检查 key 权限及网络。" + suffix
        }
        if days.contains(where: { $0["state"] as? String == "error" }) {
            return "数据请求未完成，请检查权限、网络或 $0 历史费用上限。" + suffix
        }
        if live?["connected"] as? Bool == true {
            return "实时网关已连接，等待 NDXP 数据和完整分钟切点…"
        }
        if days.contains(where: { $0["day"] as? String == today && $0["message"] as? String == "读取今日已有行情" }) {
            return "正在追赶今天的 NDXP 期权行情…\n"
                + (cached ? "历史轨迹已可用；" : "") + "今日关键位尚未就绪。"
        }
        if cached { return "历史关键位可用 · 127.0.0.1:47616\n尚未验证实时行情；计算时段为美东 09:30—16:00。" }
        return "NDXP 引擎已启动，正在验证和加载行情…\n尚未确认数据权限。"
    }
}
