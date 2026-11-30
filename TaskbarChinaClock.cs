// 刻豆 · Tickumo — 任务栏时钟 + 中国农历与日程面板（TaskbarChinaClock）
// 原理：Windows 11 不允许修改任务栏时钟的渲染内容，所以用一个外观一致、
//       置顶且不抢焦点的小窗口精确覆盖在系统时钟上方，背景色取自任务栏
//       本身，视觉上就像系统时钟被换成了中国时间（默认北京时间 UTC+8，
//       主时区可在设置中指定，时钟/日历/提醒全部跟随，见 MainClock F3）。
//       不修改系统时区、不改任何系统设置；本程序退出即恢复原样。
// 交互：左键单击时钟 = 打开/关闭日历面板（月历：农历、节气、节日、
//       干支纪年月日、法定假日"休"角标）；右键 = 菜单。
// 自测：命令行 --selftest 可校验农历/干支/节气算法，结果写入 selftest-result.txt。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle(ChinaClock.Brand.FullName)]
[assembly: System.Reflection.AssemblyProduct(ChinaClock.Brand.FullName)]
[assembly: System.Reflection.AssemblyDescription(ChinaClock.Brand.Description)]

namespace ChinaClock
{
    // 用户可见品牌集中维护；ChinaClock 的数据目录、协议及启动标识保持升级兼容。
    internal static class Brand
    {
        public const string DisplayName = "刻豆";
        public const string EnglishName = "Tickumo";
        public const string FullName = DisplayName + " · " + EnglishName;
        public const string Description = "时钟 · 农历 · 日程";
    }

    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static void Main(string[] args)
        {
            string[] a = args ?? new string[0];
            if (Array.IndexOf(a, "--selftest") >= 0)
            {
                SelfTest.Run();
                return;
            }
            if (Array.IndexOf(a, "--fetch-holidays") >= 0)
            {
                // 测试入口：同步拉取 holiday-cn 并把结果写入 fetch-result.txt（winexe 无控制台）
                Settings.Load();
                bool ok = HolidayFeed.FetchOnce();
                string report = "ok=" + ok + " count=" + (HolidayFeed.Data != null ? HolidayFeed.Data.Count : 0);
                if (HolidayFeed.Data != null)
                {
                    List<DateTime> ks = new List<DateTime>(HolidayFeed.Data.Keys);
                    ks.Sort();
                    foreach (DateTime k in ks)
                        report += "\r\n" + k.ToString("yyyy-MM-dd") + " " + HolidayFeed.Data[k];
                }
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fetch-result.txt"), report);
                return;
            }
            if (Array.IndexOf(a, "--feishu-nettest") >= 0)
            {
                // 网络冒烟：真实飞书端点 + 假凭据 → 应返回业务错误码 JSON
                // （验证 TLS/POST/JSON 解析通路；只写内存字段，不落盘设置）
                Settings.FeishuAppId = "cli_a000000000000000";
                Settings.FeishuSecretEnc = DpCred.Protect("dummy-secret");
                string tk = FeishuApi.GetToken(true);
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "feishu-nettest.txt"),
                    "token=" + (tk ?? "(null)") + "\r\nerr=" + FeishuApi.LastError);
                return;
            }
            bool openPanel = Array.IndexOf(a, "--show-panel") >= 0;
            bool openSettings = Array.IndexOf(a, "--settings") >= 0;
            bool agendaDemo = Array.IndexOf(a, "--agenda-demo") >= 0;
            bool listDemo = Array.IndexOf(a, "--list-demo") >= 0;
            bool pickerDemo = Array.IndexOf(a, "--picker-demo") >= 0;
            bool dayDemo = Array.IndexOf(a, "--day-detail") >= 0;
            // 调试入口：--pretend-dock:left|top|right 强制按指定停靠边定位（无需真的挪任务栏）
            foreach (string x in a)
                if (x.StartsWith("--pretend-dock:", StringComparison.OrdinalIgnoreCase))
                {
                    string v = x.Substring("--pretend-dock:".Length).Trim();
                    if (v.Equals("left", StringComparison.OrdinalIgnoreCase)) TaskbarLayout.PretendDock = DockEdge.Left;
                    else if (v.Equals("right", StringComparison.OrdinalIgnoreCase)) TaskbarLayout.PretendDock = DockEdge.Right;
                    else if (v.Equals("top", StringComparison.OrdinalIgnoreCase)) TaskbarLayout.PretendDock = DockEdge.Top;
                    else TaskbarLayout.PretendDock = DockEdge.Bottom;
                }

            bool createdNew;
            // 单实例互斥体（审查 R11）：默认名保持不变；CHINA_CLOCK_DATA_DIR 隔离的
            // 测试/便携实例用独立名字——否则正式时钟运行时测试实例直接退出，
            // 交互脚本拿不到窗口、截图全废
            using (new System.Threading.Mutex(true, InstanceMutexName(), out createdNew))
            {
                if (!createdNew) return; // 已有实例
                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new ClockForm(openPanel, openSettings, agendaDemo, listDemo, pickerDemo, dayDemo));
            }
        }

        // 实例互斥体名：默认数据目录 → 固定名（与历史一致）；其他目录 → 按"规范化后的
        // 绝对实际目录"派生（审查 S07：此前用环境变量原文做 MD5，"C:\A" 与 "C:\A\" 会
        // 派生出两个名字，同一份数据能跑出多个时钟与提醒逻辑）
        private static string InstanceMutexName()
        {
            string dir = NormalizeDir(AgendaStore.DataDir);
            string def = NormalizeDir(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ChinaClock"));
            if (string.Equals(dir, def, StringComparison.OrdinalIgnoreCase)) return "ChinaClock_SingleInstance";
            using (var md5 = System.Security.Cryptography.MD5.Create())
            {
                byte[] h = md5.ComputeHash(new UTF8Encoding(false).GetBytes(dir.ToLowerInvariant()));
                var sb = new StringBuilder(32);
                foreach (byte b in h) sb.Append(b.ToString("x2"));
                return "ChinaClock_SingleInstance_" + sb.ToString();
            }
        }

        // 目录规范化：绝对路径 + 去掉尾部分隔符（Windows 上 "C:\A" 与 "C:\A\" 视为同一目录）
        internal static string NormalizeDir(string dir)
        {
            return AgendaStore.NormalizeDir(dir);
        }
    }

    // ============================ 自测 ============================

    // 校验农历/干支/节气算法。锚点数据来源：
    //  - 2026-11-02 = 农历九月廿四、丙午马年、戊戌月、庚辰日（用户日历软件截图）
    //  - 2026 年节气：立冬 11-07、清明 04-05、立春 02-04
    //  - 2026 春节 02-17、2027 春节 02-06、2026 端午 06-19、2026 中秋 09-25
    //  - 1949-10-01 = 甲子日（史实）
    internal static class SelfTest
    {
        public static void Run()
        {
            List<string> lines = new List<string>();
            int fails = 0;

            DateTime d = new DateTime(2026, 11, 2);
            CalendarData.DayInfo di = CalendarData.Get(d);

            Check(lines, ref fails, "干支日 1949-10-01 = 甲子",
                CalendarData.Get(new DateTime(1949, 10, 1)).GanZhiDay == "甲子",
                CalendarData.Get(new DateTime(1949, 10, 1)).GanZhiDay);
            Check(lines, ref fails, "干支日 2026-11-02 = 庚辰", di.GanZhiDay == "庚辰", di.GanZhiDay);
            Check(lines, ref fails, "干支月 2026-11-02 = 戊戌", di.GanZhiMonth == "戊戌", di.GanZhiMonth);
            Check(lines, ref fails, "干支年 2026-11-02 = 丙午(马)", di.GanZhiYear == "丙午" && di.Animal == "马",
                di.GanZhiYear + di.Animal);
            Check(lines, ref fails, "农历 2026-11-02 = 九月廿四", di.LunarFullText == "九月廿四", di.LunarFullText);
            Check(lines, ref fails, "农历短格式 2026-11-02 = 廿四", di.LunarText == "廿四", di.LunarText);
            Check(lines, ref fails, "农历 2026-11-09 = 十月(初一显示月名)", CalendarData.Get(new DateTime(2026, 11, 9)).LunarText == "十月",
                CalendarData.Get(new DateTime(2026, 11, 9)).LunarText);

            Check(lines, ref fails, "节气 立冬 2026 = 11-07",
                CalendarData.TermDate(2026, "立冬") == new DateTime(2026, 11, 7),
                CalendarData.TermDate(2026, "立冬").ToString("yyyy-MM-dd"));
            Check(lines, ref fails, "节气 清明 2026 = 04-05",
                CalendarData.TermDate(2026, "清明") == new DateTime(2026, 4, 5),
                CalendarData.TermDate(2026, "清明").ToString("yyyy-MM-dd"));
            Check(lines, ref fails, "节气 立春 2026 = 02-04",
                CalendarData.TermDate(2026, "立春") == new DateTime(2026, 2, 4),
                CalendarData.TermDate(2026, "立春").ToString("yyyy-MM-dd"));
            Check(lines, ref fails, "节气 冬至 2026 = 12-22",
                CalendarData.TermDate(2026, "冬至") == new DateTime(2026, 12, 22),
                CalendarData.TermDate(2026, "冬至").ToString("yyyy-MM-dd"));

            Check(lines, ref fails, "春节 2026 = 02-17",
                CalendarData.LunarDate(2026, 1, 1) == new DateTime(2026, 2, 17),
                CalendarData.LunarDate(2026, 1, 1).ToString("yyyy-MM-dd"));
            Check(lines, ref fails, "春节 2027 = 02-06",
                CalendarData.LunarDate(2027, 1, 1) == new DateTime(2027, 2, 6),
                CalendarData.LunarDate(2027, 1, 1).ToString("yyyy-MM-dd"));
            Check(lines, ref fails, "除夕(丙午年前夜) = 2026-02-16",
                CalendarData.CnyDate(2026).AddDays(-1) == new DateTime(2026, 2, 16),
                CalendarData.CnyDate(2026).AddDays(-1).ToString("yyyy-MM-dd"));
            Check(lines, ref fails, "端午 2026 = 06-19",
                CalendarData.LunarDate(2026, 5, 5) == new DateTime(2026, 6, 19),
                CalendarData.LunarDate(2026, 5, 5).ToString("yyyy-MM-dd"));
            Check(lines, ref fails, "中秋 2026 = 09-25",
                CalendarData.LunarDate(2026, 8, 15) == new DateTime(2026, 9, 25),
                CalendarData.LunarDate(2026, 8, 15).ToString("yyyy-MM-dd"));

            Check(lines, ref fails, "法定休 2026-10-01", CalendarData.IsStatutoryRest(new DateTime(2026, 10, 1)), "");
            Check(lines, ref fails, "法定休 2026-02-17(春节)", CalendarData.IsStatutoryRest(new DateTime(2026, 2, 17)), "");
            Check(lines, ref fails, "法定休 2026-02-16(除夕)", CalendarData.IsStatutoryRest(new DateTime(2026, 2, 16)), "");
            Check(lines, ref fails, "法定休 2026-04-05(清明)", CalendarData.IsStatutoryRest(new DateTime(2026, 4, 5)), "");
            // 审查 T11：基础法定节日按 2025 年施行办法恒定，不设上限年、不漏假期次日/次日段
            Check(lines, ref fails, "法定休 2025-05-02(劳动节第2天,离线)", CalendarData.IsStatutoryRest(new DateTime(2025, 5, 2)), "");
            Check(lines, ref fails, "法定休 2026-10-02(国庆第2天,离线)", CalendarData.IsStatutoryRest(new DateTime(2026, 10, 2)), "");
            Check(lines, ref fails, "法定休 2026-10-03(国庆第3天,离线)", CalendarData.IsStatutoryRest(new DateTime(2026, 10, 3)), "");
            Check(lines, ref fails, "法定休 2027-01-01(元旦,离线不再受上限年限制)", CalendarData.IsStatutoryRest(new DateTime(2027, 1, 1)), "");
            Check(lines, ref fails, "法定休 2027-02-05(除夕,离线)", CalendarData.IsStatutoryRest(new DateTime(2027, 2, 5)), "");
            Check(lines, ref fails, "法定休 2027-02-08(初三,离线)", CalendarData.IsStatutoryRest(new DateTime(2027, 2, 8)), "");
            Check(lines, ref fails, "非法定 2026-10-08 无休标记", !CalendarData.IsStatutoryRest(new DateTime(2026, 10, 8)), "");
            Check(lines, ref fails, "非法定 2024-10-02(办法施行前不标注)", !CalendarData.IsStatutoryRest(new DateTime(2024, 10, 2)), "");
            Check(lines, ref fails, "角标 2026-10-01 = 休", CalendarData.Get(new DateTime(2026, 10, 1)).Badge == "休",
                CalendarData.Get(new DateTime(2026, 10, 1)).Badge ?? "(null)");
            Check(lines, ref fails, "普通工作日无角标 2026-11-03", CalendarData.Get(new DateTime(2026, 11, 3)).Badge == null,
                CalendarData.Get(new DateTime(2026, 11, 3)).Badge ?? "(null)");
            Check(lines, ref fails, "周末默认休 2026-11-07(周六)", CalendarData.Get(new DateTime(2026, 11, 7)).Badge == "休",
                CalendarData.Get(new DateTime(2026, 11, 7)).Badge ?? "(null)");
            Check(lines, ref fails, "离线法定角标 2027-02-05(除夕,周五)", CalendarData.Get(new DateTime(2027, 2, 5)).Badge == "休",
                CalendarData.Get(new DateTime(2027, 2, 5)).Badge ?? "(null)");
            Check(lines, ref fails, "离线法定角标 2027-02-08(初三,周一)", CalendarData.Get(new DateTime(2027, 2, 8)).Badge == "休",
                CalendarData.Get(new DateTime(2027, 2, 8)).Badge ?? "(null)");
            Check(lines, ref fails, "周末仍休 2027-02-06(春节,周六)", CalendarData.Get(new DateTime(2027, 2, 6)).Badge == "休",
                CalendarData.Get(new DateTime(2027, 2, 6)).Badge ?? "(null)");

            // holiday-cn 解析（含节日名）+ ISO 周数 + 日程行解析
            string sampleJson = "{\"year\":2027,\"days\":[{\"name\":\"元旦\",\"date\":\"2027-01-01\",\"isOffDay\":true},"
                + "{\"name\":\"春节\",\"date\":\"2027-02-08\",\"isOffDay\":true},{\"name\":\"调休上班\",\"date\":\"2027-02-06\",\"isOffDay\":false}]}";
            Dictionary<DateTime, string> names = new Dictionary<DateTime, string>();
            Dictionary<DateTime, string> parsed = CalendarData.ParseHolidayCn(sampleJson, names);
            Check(lines, ref fails, "holiday-cn 解析条数 = 3", parsed.Count == 3, parsed.Count.ToString());
            Check(lines, ref fails, "holiday-cn 2027-01-01 = 休", parsed.ContainsKey(new DateTime(2027, 1, 1)) && parsed[new DateTime(2027, 1, 1)] == "休", "");
            Check(lines, ref fails, "holiday-cn 2027-02-06 = 班", parsed.ContainsKey(new DateTime(2027, 2, 6)) && parsed[new DateTime(2027, 2, 6)] == "班", "");
            Check(lines, ref fails, "holiday-cn 名称解析 春节", names.ContainsKey(new DateTime(2027, 2, 8)) && names[new DateTime(2027, 2, 8)] == "春节", "");
            Check(lines, ref fails, "ISO 周数 2026-01-01 = 1", CalendarData.IsoWeek(new DateTime(2026, 1, 1)) == 1,
                CalendarData.IsoWeek(new DateTime(2026, 1, 1)).ToString());
            Check(lines, ref fails, "ISO 周数 2027-01-01 = 53", CalendarData.IsoWeek(new DateTime(2027, 1, 1)) == 53,
                CalendarData.IsoWeek(new DateTime(2027, 1, 1)).ToString());

            AgendaItem it1 = AgendaStore.ParseLine("农历 08-15|妈妈生日");
            Check(lines, ref fails, "日程解析 农历每年", it1 != null && it1.LunarMonth == 8 && it1.LunarDay == 15 && it1.Yearly,
                it1 == null ? "(null)" : it1.LunarMonth + "/" + it1.LunarDay);
            AgendaItem it2 = AgendaStore.ParseLine("每年 05-20|15:00 结婚纪念日");
            Check(lines, ref fails, "日程解析 公历每年+时间", it2 != null && it2.SolarMonth == 5 && it2.SolarDay == 20 && it2.Time == "15:00",
                it2 == null ? "(null)" : it2.SolarMonth + "/" + it2.SolarDay + " " + (it2.Time ?? ""));
            AgendaItem it3 = AgendaStore.ParseLine("2026-11-04|提交周报");
            Check(lines, ref fails, "日程解析 一次性", it3 != null && it3.Date == new DateTime(2026, 11, 4) && !it3.Yearly && it3.Time == null,
                it3 == null ? "(null)" : it3.Date.ToString("yyyy-MM-dd"));
            Check(lines, ref fails, "日程解析 非法行返回 null", AgendaStore.ParseLine("随便一行") == null, "");
            AgendaItem it4 = AgendaStore.ParseLine("2026-01-01 2026-01-05|出差");
            Check(lines, ref fails, "日程解析 跨天区间", it4 != null && it4.IsMultiDay && it4.Date == new DateTime(2026, 1, 1)
                && it4.EndDate == new DateTime(2026, 1, 5) && it4.Text == "出差",
                it4 == null ? "(null)" : it4.Date.ToString("yyyy-MM-dd") + ".." + it4.EndDate.ToString("yyyy-MM-dd"));
            Check(lines, ref fails, "日程解析 跨天非法(倒序)=null", AgendaStore.ParseLine("2026-01-05 2026-01-01|出差") == null, "");
            Check(lines, ref fails, "角标原因 国庆节(在线名)", CalendarData.BadgeReason(new DateTime(2026, 10, 1), "休", null) != null,
                CalendarData.BadgeReason(new DateTime(2026, 10, 1), "休", null) ?? "(null)");

            // ---- F1：黄历（Almanac 纯函数）----
            Check(lines, ref fails, "六十甲子序 甲子=0", Almanac.GanZhiIndex("甲子") == 0,
                Almanac.GanZhiIndex("甲子").ToString());
            Check(lines, ref fails, "六十甲子序 甲申=20", Almanac.GanZhiIndex("甲申") == 20,
                Almanac.GanZhiIndex("甲申").ToString());
            Check(lines, ref fails, "六十甲子序 庚辰=16", Almanac.GanZhiIndex("庚辰") == 16,
                Almanac.GanZhiIndex("庚辰").ToString());
            Check(lines, ref fails, "纳音 甲子=海中金", Almanac.Nayin("甲子") == "海中金", Almanac.Nayin("甲子"));
            Check(lines, ref fails, "纳音 甲申=泉中水", Almanac.Nayin("甲申") == "泉中水", Almanac.Nayin("甲申"));
            Check(lines, ref fails, "纳音 庚辰=白蜡金", Almanac.Nayin("庚辰") == "白蜡金", Almanac.Nayin("庚辰"));
            Check(lines, ref fails, "纳音 壬戌=大海水", Almanac.Nayin("壬戌") == "大海水", Almanac.Nayin("壬戌"));
            Check(lines, ref fails, "冲煞 甲申=冲虎（甲寅）·煞南", Almanac.ChongSha("甲申") == "冲虎（甲寅）· 煞南",
                Almanac.ChongSha("甲申") ?? "(null)");
            Check(lines, ref fails, "建星 甲子日/酉月=平", Almanac.Officer("甲子", "癸酉") == "平",
                Almanac.Officer("甲子", "癸酉") ?? "(null)");
            bool yl1949;
            string zs1949 = Almanac.ZhiShen("甲子", "癸酉", out yl1949);
            Check(lines, ref fails, "值神 甲子日/酉月=司命(黄道)", zs1949 == "司命" && yl1949, zs1949 + (yl1949 ? "/黄道" : "/黑道"));
            bool structOk = true; string structBad = "";
            string[] offNames = { "建", "除", "满", "平", "定", "执", "破", "危", "成", "收", "开", "闭" };
            string[] zsNames = { "青龙", "明堂", "天刑", "朱雀", "金匮", "天德", "白虎", "玉堂", "天牢", "玄武", "司命", "勾陈" };
            for (DateTime t = new DateTime(2026, 1, 1); t.Year == 2026 && structOk; t = t.AddDays(1))
            {
                CalendarData.DayInfo di2 = CalendarData.Get(t);
                string off2 = Almanac.Officer(di2.GanZhiDay, di2.GanZhiMonth);
                bool y2; string zs2 = Almanac.ZhiShen(di2.GanZhiDay, di2.GanZhiMonth, out y2);
                if (Array.IndexOf(offNames, off2) < 0 || Almanac.Yi(off2) == null || Almanac.Ji(off2) == null ||
                    Array.IndexOf(zsNames, zs2) < 0 || Almanac.Nayin(di2.GanZhiDay) == null)
                {
                    structOk = false; structBad = t.ToString("yyyy-MM-dd") + " " + di2.GanZhiDay + "/" + di2.GanZhiMonth;
                }
            }
            Check(lines, ref fails, "2026 全年黄历字段有效性", structOk, structBad);

            // ---- F5：黄历扩充维度（时柱/吉神/百忌）----
            Check(lines, ref fails, "时柱 庚辰日15点=甲申", Almanac.HourPillar("庚辰", 15) == "甲申",
                Almanac.HourPillar("庚辰", 15) ?? "(null)");
            Check(lines, ref fails, "时柱 甲子日23点=甲子", Almanac.HourPillar("甲子", 23) == "甲子",
                Almanac.HourPillar("甲子", 23) ?? "(null)");
            Check(lines, ref fails, "时柱 乙丑日0点=丙子", Almanac.HourPillar("乙丑", 0) == "丙子",
                Almanac.HourPillar("乙丑", 0) ?? "(null)");
            Check(lines, ref fails, "时辰名 15点=申", Almanac.HourName(15) == "申",
                Almanac.HourName(15) ?? "(null)");
            Check(lines, ref fails, "喜神 甲子日=东北", Almanac.XiShen("甲子") == "东北",
                Almanac.XiShen("甲子") ?? "(null)");
            Check(lines, ref fails, "喜神 乙丑日=西北", Almanac.XiShen("乙丑") == "西北",
                Almanac.XiShen("乙丑") ?? "(null)");
            Check(lines, ref fails, "喜神 丁卯日=正南", Almanac.XiShen("丁卯") == "正南",
                Almanac.XiShen("丁卯") ?? "(null)");
            Check(lines, ref fails, "财神 甲子日=东北", Almanac.CaiShen("甲子") == "东北",
                Almanac.CaiShen("甲子") ?? "(null)");
            Check(lines, ref fails, "财神 丙寅日=西南", Almanac.CaiShen("丙寅") == "西南",
                Almanac.CaiShen("丙寅") ?? "(null)");
            Check(lines, ref fails, "财神 壬申日=正南", Almanac.CaiShen("壬申") == "正南",
                Almanac.CaiShen("壬申") ?? "(null)");
            Check(lines, ref fails, "百忌 甲子日", Almanac.PengZu("甲子") == "甲不开仓 · 子不问卜",
                Almanac.PengZu("甲子") ?? "(null)");

            // ---- F5：月相 / 数九 / 三伏 / 物候 / 下一节气 ----
            Check(lines, ref fails, "月相 2026-09-25(中秋)=满月", CalendarData.MoonPhase(new DateTime(2026, 9, 25)) == "满月（望）",
                CalendarData.MoonPhase(new DateTime(2026, 9, 25)));
            Check(lines, ref fails, "月相 2026-11-02(廿四)=残月", CalendarData.MoonPhase(new DateTime(2026, 11, 2)) == "残月",
                CalendarData.MoonPhase(new DateTime(2026, 11, 2)));
            Check(lines, ref fails, "月相 2026-11-09(初一)=新月", CalendarData.MoonPhase(new DateTime(2026, 11, 9)) == "新月（朔）",
                CalendarData.MoonPhase(new DateTime(2026, 11, 9)));
            Check(lines, ref fails, "数九 2026冬至=一九第1天", CalendarData.ShuJiu(new DateTime(2026, 12, 22)) == "一九 第1天",
                CalendarData.ShuJiu(new DateTime(2026, 12, 22)) ?? "(null)");
            Check(lines, ref fails, "数九 2027-01-13=三九第5天", CalendarData.ShuJiu(new DateTime(2027, 1, 13)) == "三九 第5天",
                CalendarData.ShuJiu(new DateTime(2027, 1, 13)) ?? "(null)");
            Check(lines, ref fails, "数九 夏季=null", CalendarData.ShuJiu(new DateTime(2026, 6, 1)) == null, "");
            // 三伏锚点：2025 初伏 07-20（国务院口径实测一致）、2026 初/中/末伏由同一算法推得
            Check(lines, ref fails, "三伏 2025-07-20=初伏第1天", CalendarData.SanFu(new DateTime(2025, 7, 20)) == "初伏 第1天",
                CalendarData.SanFu(new DateTime(2025, 7, 20)) ?? "(null)");
            Check(lines, ref fails, "三伏 2026-07-16=初伏第2天", CalendarData.SanFu(new DateTime(2026, 7, 16)) == "初伏 第2天",
                CalendarData.SanFu(new DateTime(2026, 7, 16)) ?? "(null)");
            Check(lines, ref fails, "三伏 2026-06-01=null", CalendarData.SanFu(new DateTime(2026, 6, 1)) == null, "");
            Check(lines, ref fails, "物候 立冬2026 初候=水始冰", CalendarData.Hou(new DateTime(2026, 11, 7)) == "水始冰",
                CalendarData.Hou(new DateTime(2026, 11, 7)) ?? "(null)");
            Check(lines, ref fails, "物候 立冬2026 二候=地始冻", CalendarData.Hou(new DateTime(2026, 11, 12)) == "地始冻",
                CalendarData.Hou(new DateTime(2026, 11, 12)) ?? "(null)");
            Check(lines, ref fails, "物候 冬至2026 初候=蚯蚓结", CalendarData.Hou(new DateTime(2026, 12, 22)) == "蚯蚓结",
                CalendarData.Hou(new DateTime(2026, 12, 22)) ?? "(null)");
            DateTime ntD; string ntN;
            bool ntOk = CalendarData.NextTerm(new DateTime(2026, 11, 2), out ntD, out ntN);
            Check(lines, ref fails, "下一节气 2026-11-02 → 立冬", ntOk && ntN == "立冬" && ntD == new DateTime(2026, 11, 7),
                ntN + " " + ntD.ToString("yyyy-MM-dd"));

            // ---- F5：倒数日 / 每日一言 / 新增节日 ----
            AgendaItem cd1 = AgendaStore.ParseLine("倒数 2027-06-07|高考");
            Check(lines, ref fails, "倒数解析 倒数 2027-06-07|高考",
                cd1 != null && cd1.Countdown && cd1.Date == new DateTime(2027, 6, 7) && cd1.Text == "高考",
                cd1 == null ? "(null)" : cd1.Text);
            Check(lines, ref fails, "倒数解析 非法日期=null", AgendaStore.ParseLine("倒数 2027-13-99|高考") == null, "");
            string q5 = CalendarData.DailyQuote(new DateTime(2026, 11, 2));
            Check(lines, ref fails, "每日一言 非空且含出处", q5 != null && q5.Contains("「") && q5.Contains("——"), q5 ?? "(null)");
            Check(lines, ref fails, "节日 母亲节 2026-05-10", CalendarData.Get(new DateTime(2026, 5, 10)).Festival == "母亲节",
                CalendarData.Get(new DateTime(2026, 5, 10)).Festival ?? "(null)");
            Check(lines, ref fails, "节日 父亲节 2026-06-21", CalendarData.Get(new DateTime(2026, 6, 21)).Festival == "父亲节",
                CalendarData.Get(new DateTime(2026, 6, 21)).Festival ?? "(null)");
            Check(lines, ref fails, "节日 寒食=清明前一天", CalendarData.Get(CalendarData.TermDate(2026, "清明").AddDays(-1)).Festival == "寒食",
                CalendarData.Get(CalendarData.TermDate(2026, "清明").AddDays(-1)).Festival ?? "(null)");
            Check(lines, ref fails, "节日 小年(腊月廿三)", CalendarData.Get(CalendarData.LunarDate(2026, 12, 23)).Festival == "小年",
                CalendarData.Get(CalendarData.LunarDate(2026, 12, 23)).Festival ?? "(null)");
            Check(lines, ref fails, "节日 上巳(三月初三)", CalendarData.Get(CalendarData.LunarDate(2026, 3, 3)).Festival == "上巳",
                CalendarData.Get(CalendarData.LunarDate(2026, 3, 3)).Festival ?? "(null)");
            // ---- F6：二十八星宿 / 提前 N 天提醒 / 配置备份解析 ----
            Check(lines, ref fails, "星宿 1986-05-29=斗木獬(锚点)", CalendarData.Xiu(new DateTime(1986, 5, 29)) == "斗木獬",
                CalendarData.Xiu(new DateTime(1986, 5, 29)));
            Check(lines, ref fails, "星宿 1986-05-29 属北方玄武(锚点)", CalendarData.XiuRegion(new DateTime(1986, 5, 29)) == "北方玄武",
                CalendarData.XiuRegion(new DateTime(1986, 5, 29)));
            Check(lines, ref fails, "星宿 1986-05-30=牛金牛(次日顺推)", CalendarData.Xiu(new DateTime(1986, 5, 30)) == "牛金牛",
                CalendarData.Xiu(new DateTime(1986, 5, 30)));
            Check(lines, ref fails, "星宿 1986-05-28=箕水豹(前日回推)", CalendarData.Xiu(new DateTime(1986, 5, 28)) == "箕水豹",
                CalendarData.Xiu(new DateTime(1986, 5, 28)));
            AgendaItem it5 = AgendaStore.ParseLine("提前 3 2027-06-07|高考");
            Check(lines, ref fails, "日程解析 提前3天", it5 != null && it5.AdvanceDays == 3 && it5.Date == new DateTime(2027, 6, 7) && it5.Text == "高考",
                it5 == null ? "(null)" : "提前" + it5.AdvanceDays);
            AgendaItem it6 = AgendaStore.ParseLine("提前 2 倒数 2028-06-07|高考");
            Check(lines, ref fails, "日程解析 提前+倒数组合", it6 != null && it6.AdvanceDays == 2 && it6.Countdown && it6.Text == "高考",
                it6 == null ? "(null)" : (it6.Countdown ? "倒数" : "") + "提前" + it6.AdvanceDays);
            AgendaItem it7 = AgendaStore.ParseLine("提前 1 每年 05-20|纪念日");
            Check(lines, ref fails, "日程解析 提前+每年组合", it7 != null && it7.AdvanceDays == 1 && it7.Yearly,
                it7 == null ? "(null)" : (it7.Yearly ? "每年" : "") + "提前" + it7.AdvanceDays);
            // ---- 英文别名（MCP bridge / 跨平台脚本写入场景；写侧仍输出中文规范形）----
            AgendaItem al1 = AgendaStore.ParseLine("countdown 2027-06-07|高考");
            Check(lines, ref fails, "别名 countdown=倒数", al1 != null && al1.Countdown && al1.Date == new DateTime(2027, 6, 7) && al1.Text == "高考",
                al1 == null ? "(null)" : al1.Text);
            AgendaItem al2 = AgendaStore.ParseLine("lunar 08-15|妈妈生日");
            Check(lines, ref fails, "别名 lunar=农历每年", al2 != null && al2.LunarMonth == 8 && al2.LunarDay == 15 && al2.Yearly,
                al2 == null ? "(null)" : al2.LunarMonth + "/" + al2.LunarDay);
            AgendaItem al3 = AgendaStore.ParseLine("yearly 05-20|15:00 纪念日");
            Check(lines, ref fails, "别名 yearly=公历每年+时间", al3 != null && al3.SolarMonth == 5 && al3.SolarDay == 20 && al3.Time == "15:00",
                al3 == null ? "(null)" : al3.SolarMonth + "/" + al3.SolarDay + " " + (al3.Time ?? ""));
            AgendaItem al4 = AgendaStore.ParseLine("solar 05-20|纪念日");
            Check(lines, ref fails, "别名 solar=公历每年", al4 != null && al4.SolarMonth == 5 && al4.SolarDay == 20 && al4.Yearly,
                al4 == null ? "(null)" : al4.SolarMonth + "/" + al4.SolarDay);
            AgendaItem al5 = AgendaStore.ParseLine("advance 3 2027-06-07|高考");
            Check(lines, ref fails, "别名 advance=提前", al5 != null && al5.AdvanceDays == 3 && al5.Date == new DateTime(2027, 6, 7) && al5.Text == "高考",
                al5 == null ? "(null)" : "advance" + al5.AdvanceDays);
            AgendaItem al6 = AgendaStore.ParseLine("Advance 2 Countdown 2028-06-07|高考");
            Check(lines, ref fails, "别名 advance+countdown 组合且大小写不敏感", al6 != null && al6.AdvanceDays == 2 && al6.Countdown && al6.Text == "高考",
                al6 == null ? "(null)" : (al6.Countdown ? "countdown" : "") + "advance" + al6.AdvanceDays);
            string bundle5 = "# ChinaClock 配置备份 v1\r\n[settings]\r\nShowSeconds=true\r\nThemeMode=2\r\n\r\n[holidays]\r\n休 2026-10-01 2026-10-08\r\n\r\n[agenda]\r\n2026-11-05|提交周报\r\n";
            Dictionary<string, string> secs5 = ConfigBundle.Parse(bundle5);
            Check(lines, ref fails, "备份解析 三段齐全", secs5 != null && secs5.Count == 3
                && secs5["settings"].Contains("ThemeMode=2")
                && secs5["holidays"].Contains("休 2026-10-01 2026-10-08")
                && secs5["agenda"].Contains("2026-11-05|提交周报"),
                secs5 == null ? "(null)" : string.Join(",", new List<string>(secs5.Keys).ToArray()));
            Check(lines, ref fails, "备份解析 无文件头=null", ConfigBundle.Parse("随便什么内容") == null, "");

            DateTime nf5D; string nf5N;
            bool nf5Ok = CalendarData.NextFestival(new DateTime(2026, 2, 20), out nf5D, out nf5N);
            Check(lines, ref fails, "下一节日 2026-02-20 → 元宵", nf5Ok && nf5N == "元宵",
                nf5N + " " + nf5D.ToString("yyyy-MM-dd"));

            // ---- F1：任务栏停靠几何（合成矩形）----
            Rectangle scr = Rectangle.FromLTRB(0, 0, 1920, 1080);
            Check(lines, ref fails, "停靠检测 底部", TaskbarLayout.Detect(Rectangle.FromLTRB(0, 1040, 1920, 1080), scr) == DockEdge.Bottom, "");
            Check(lines, ref fails, "停靠检测 顶部", TaskbarLayout.Detect(Rectangle.FromLTRB(0, 0, 1920, 48), scr) == DockEdge.Top, "");
            Check(lines, ref fails, "停靠检测 左侧", TaskbarLayout.Detect(Rectangle.FromLTRB(0, 0, 58, 1080), scr) == DockEdge.Left, "");
            Check(lines, ref fails, "停靠检测 右侧", TaskbarLayout.Detect(Rectangle.FromLTRB(1862, 0, 1920, 1080), scr) == DockEdge.Right, "");
            Rectangle gLeft = TaskbarLayout.GuessClockRect(Rectangle.FromLTRB(0, 0, 58, 1080), DockEdge.Left, false);
            Check(lines, ref fails, "几何估算 左侧=底部锚定", gLeft.Bottom <= 1080 && gLeft.Top > 900 && gLeft.Left >= 0 && gLeft.Right <= 58, gLeft.ToString());
            Rectangle gTop = TaskbarLayout.GuessClockRect(Rectangle.FromLTRB(0, 0, 1920, 48), DockEdge.Top, false);
            Check(lines, ref fails, "几何估算 顶部=右端+垂直居中", gTop.Right <= 1920 && gTop.Top >= 0 && gTop.Bottom <= 48, gTop.ToString());
            Rectangle gB11 = TaskbarLayout.GuessClockRect(Rectangle.FromLTRB(0, 1032, 1920, 1080), DockEdge.Bottom, false);
            Rectangle gB10 = TaskbarLayout.GuessClockRect(Rectangle.FromLTRB(0, 1032, 1920, 1080), DockEdge.Bottom, true);
            Check(lines, ref fails, "几何估算 Win10 底部预留操作中心带（比 Win11 左移且在栏内）",
                gB10.Right < gB11.Right && gB10.Right <= 1920 && gB10.Top >= 1032 && gB10.Bottom <= 1080, gB10 + " vs " + gB11);

            // ---- 时钟元素名匹配（Win10 22H2 zh-CN 覆盖右偏的回归用例）----
            Check(lines, ref fails, "时钟名 时间开头(Win11)", ClockForm.TimeNameRx.IsMatch("17:22"), "");
            Check(lines, ref fails, "时钟名 时间+星期", ClockForm.TimeNameRx.IsMatch("19:06:13 星期一"), "");
            Check(lines, ref fails, "时钟名 zh-CN Win10（系统时钟前缀）", ClockForm.TimeNameRx.IsMatch("系统时钟, 17:22, ?2026/?11/?6"), "");
            Check(lines, ref fails, "时钟名 en-US Win10（System clock 前缀）", ClockForm.TimeNameRx.IsMatch("System clock, 17:22, 11/6/2026"), "");
            Check(lines, ref fails, "时钟名 en-US Win11（Clock 前缀）", ClockForm.TimeNameRx.IsMatch("Clock 4:18 AM\n11/6/2026"), "");
            Check(lines, ref fails, "时钟名 zh-CN Win11（时钟前缀，切中文后图标重叠的回归用例）",
                ClockForm.TimeNameRx.IsMatch("时钟 5:33 PM\n11/19/2026"), "");
            Check(lines, ref fails, "时钟名 zh-TW Win11（時鐘前缀）", ClockForm.TimeNameRx.IsMatch("時鐘 5:33 PM\n2026/11/19"), "");
            Check(lines, ref fails, "时钟名排除 操作中心通知", !ClockForm.TimeNameRx.IsMatch("操作中心，2 个新通知"), "");
            Check(lines, ref fails, "时钟名排除 纯日期开头", !ClockForm.TimeNameRx.IsMatch("2026年11月6日"), "");
            Rectangle fLeft = TaskbarLayout.FitTarget(new Rectangle(6, 1000, 46, 60),
                Rectangle.FromLTRB(0, 0, 58, 1080), DockEdge.Left, 120, 64, false);
            Check(lines, ref fails, "覆盖定位 左侧=底锚+钳制", fLeft.Bottom <= 1079 && fLeft.Left >= 1, fLeft.ToString());
            Rectangle fBottom = TaskbarLayout.FitTarget(new Rectangle(1800, 1042, 100, 36),
                Rectangle.FromLTRB(0, 1040, 1920, 1080), DockEdge.Bottom, 110, 36, false);
            Check(lines, ref fails, "覆盖定位 底部=右锚+垂直居中",
                fBottom.Right <= 1919 && Math.Abs((fBottom.Top + fBottom.Height / 2) - 1060) <= 2, fBottom.ToString());
            // Win11 宽内容（秒+星期行）不再向左压托盘图标：左缘=原生钟左缘-4，其余向右扩
            Rectangle trayB = Rectangle.FromLTRB(0, 1032, 1920, 1080);
            Rectangle fWide = TaskbarLayout.FitTarget(new Rectangle(1807, 1042, 69, 36), trayB, DockEdge.Bottom, 110, 40, false);
            Check(lines, ref fails, "覆盖定位 Win11 宽内容=左缘钳制不压图标",
                fWide.Left == 1803 && fWide.Right == 1913, fWide.ToString());
            Rectangle fOver = TaskbarLayout.FitTarget(new Rectangle(1807, 1042, 69, 36), trayB, DockEdge.Bottom, 129, 40, false);
            Check(lines, ref fails, "覆盖定位 Win11 全宽放不下=回右锚", fOver.Left == 1751, fOver.ToString());
            // 预算恰满（maxW=115）时左移必须成功——缩字号阈值与窗口留白不一致时会差 2px 掉进
            // 右锚回退、压住音量按钮，此用例锁住该边界（见 FitToNativeClock 的 Pad 注释）
            Rectangle fEdge = TaskbarLayout.FitTarget(new Rectangle(1807, 1042, 69, 36), trayB, DockEdge.Bottom, 115, 40, false);
            Check(lines, ref fails, "覆盖定位 Win11 恰满预算=左移成功不压音量", fEdge.Left == 1803 && fEdge.Right == 1918, fEdge.ToString());
            Rectangle fW10 = TaskbarLayout.FitTarget(new Rectangle(1807, 1042, 69, 36), trayB, DockEdge.Bottom, 129, 40, true);
            Check(lines, ref fails, "覆盖定位 Win10 宽内容=维持右锚（右侧是操作中心）", fW10.Left == 1751, fW10.ToString());
            DateTime nf; string nn;
            bool nfOk = CalendarData.NextFestival(new DateTime(2026, 11, 3), out nf, out nn);
            Check(lines, ref fails, "下一节日 2026-11-03 → 元旦", nfOk && nn == "元旦" && nf == new DateTime(2027, 1, 1),
                nn + " " + nf.ToString("yyyy-MM-dd"));

            // ---- B10：飞书同步（JSON 解析/编码、DPAPI、行集合合并、快照、摘要）----
            Dictionary<string, object> jd = Json.Obj(Json.Parse(
                "{\"code\":0,\"msg\":\"ok\",\"expire\":7200,\"data\":{\"items\":[" +
                "{\"record_id\":\"rec1\",\"fields\":{\"日程\":[{\"text\":\"每年 05-20|纪念\"},{\"text\":\"日\"}]}},{\"record_id\":\"rec2\"}]}}"));
            Dictionary<string, object> jdata = jd != null ? Json.Obj(Json.Val(jd, "data")) : null;
            List<object> jitems = jdata != null ? Json.Arr(Json.Val(jdata, "items")) : null;
            Check(lines, ref fails, "JSON 嵌套解析+数字+字符串", jd != null && jdata != null && jitems != null && jitems.Count == 2
                && (int)Json.Num(jd, "code", -1) == 0 && Json.Str(jd, "msg") == "ok"
                && (int)Json.Num(jd, "expire", 0) == 7200,
                jd == null ? "(null)" : (jitems == null ? "(no items)" : jitems.Count.ToString()));
            string jline1 = null;
            if (jitems != null)
            {
                var rec = Json.Obj(jitems[0]);
                var fields = rec != null ? Json.Obj(Json.Val(rec, "fields")) : null;
                jline1 = fields != null ? FeishuApi.FieldText(Json.Val(fields, "日程")) : null;
            }
            Check(lines, ref fails, "JSON segment 数组取文本(日程列)", jline1 == "每年 05-20|纪念日",
                jline1 == null ? "(null)" : jline1);
            Check(lines, ref fails, "JSON 纯字符串字段取值", FeishuApi.FieldText("abc") == "abc", "");
            // 建表接口真实包裹结构回归：业务字段在 data.app 下（实测 2026-11-27）
            var ctop = Json.Obj(Json.Parse("{\"code\":0,\"msg\":\"success\",\"data\":{\"app\":{\"app_token\":\"A1\",\"default_table_id\":\"T1\",\"url\":\"https://x.feishu.cn/base/A1\"}}}"));
            var capp = ctop != null ? Json.Obj(Json.Val(Json.Obj(Json.Val(ctop, "data")), "app")) : null;
            Check(lines, ref fails, "建表响应 data.app 包裹解析(真实结构回归)",
                capp != null && Json.Str(capp, "app_token") == "A1" && Json.Str(capp, "default_table_id") == "T1"
                && Json.Str(capp, "url") == "https://x.feishu.cn/base/A1",
                capp == null ? "(null)" : Json.Str(capp, "app_token"));
            object esc = Json.Parse("\"a\\\"b\\\\c\\u4e2d\\n\\t\"");
            Check(lines, ref fails, "JSON 转义解析", esc is string && (string)esc == "a\"b\\c中\n\t",
                esc is string ? ((string)esc).Replace("\n", "\\n").Replace("\t", "\\t") : "(null)");
            Check(lines, ref fails, "JSON 编码转义往返", (string)Json.Parse(Json.Encode("引\"号\\斜杠\n换行中")) == "引\"号\\斜杠\n换行中", "");
            Check(lines, ref fails, "JSON 非法输入=null",
                Json.Parse("{bad") == null && Json.Parse("[] x") == null && Json.Parse(null) == null
                && Json.Parse("{\"a\":tru}") == null, "");
            Check(lines, ref fails, "JSON 空对象/空数组/null/布尔",
                Json.Obj(Json.Parse("{}")) != null && Json.Obj(Json.Parse("{}")).Count == 0
                && Json.Arr(Json.Parse("[]")) != null && Json.Arr(Json.Parse("[]")).Count == 0
                && Json.Parse("null") == null && (bool)Json.Parse("true") == true, "");
            string dpEnc = DpCred.Protect("secret-测试✓123");
            Check(lines, ref fails, "DPAPI 加密→解密往返", dpEnc.Length > 0 && DpCred.Unprotect(dpEnc) == "secret-测试✓123",
                dpEnc.Length.ToString());
            Check(lines, ref fails, "DPAPI 空值/坏密文安全", DpCred.Protect("") == "" && DpCred.Unprotect("not-base64!!") == "", "");
            List<string> fl = AgendaStore.FilterLines(new string[]
            {
                "# 注释", "", "  ", "2026-11-05|提交周报", "每年 5-20|纪念", "每年 05-20|纪念",
                "2026-11-05|提交周报", "垃圾行", "  2026-01-01 2026-01-05|出差  "
            });
            Check(lines, ref fails, "FilterLines 剔注释/非法/Trim/去重",
                fl.Count == 4 && fl[0] == "2026-11-05|提交周报" && fl[3] == "2026-01-01 2026-01-05|出差",
                fl.Count + ":" + (fl.Count > 0 ? fl[0] : ""));
            List<string> m1 = FeishuSync.Merge(
                new List<string> { "2026-01-01|A", "2026-01-02|B" },
                new List<string> { "2026-01-01|A", "2026-01-02|B", "2026-01-03|C" },
                new List<string> { "2026-01-02|B" });
            Check(lines, ref fails, "三方合并 本地增+远端删",
                m1.Count == 2 && m1.Contains("2026-01-02|B") && m1.Contains("2026-01-03|C"),
                string.Join(",", m1.ToArray()));
            List<string> m2 = FeishuSync.Merge(
                new List<string> { "2026-01-01|A" },
                new List<string> { "2026-01-01|A" },
                new List<string> { "2026-01-01|A", "农历 08-15|中秋" });
            Check(lines, ref fails, "三方合并 远端增(手机端)", m2.Count == 2 && m2.Contains("农历 08-15|中秋"),
                string.Join(",", m2.ToArray()));
            List<string> m3 = FeishuSync.Merge(
                new List<string> { "2026-01-01|A" },
                new List<string> { "2026-01-01|A本地版" },
                new List<string> { "2026-01-01|A远端版" });
            Check(lines, ref fails, "三方合并 冲突=两版都保留(宁多勿丢)",
                m3.Count == 2 && m3.Contains("2026-01-01|A本地版") && m3.Contains("2026-01-01|A远端版"),
                string.Join(",", m3.ToArray()));
            List<string> m4 = FeishuSync.Merge(
                new List<string> { },
                new List<string> { "2026-01-01|A" },
                new List<string> { "2026-01-02|B" });
            Check(lines, ref fails, "三方合并 首连(快照空)=并集无删除", m4.Count == 2, string.Join(",", m4.ToArray()));
            List<string> m5 = FeishuSync.Merge(
                new List<string> { "2026-05-01|晚" },
                new List<string> { "2026-05-01|晚", "倒数 2027-06-07|高考", "倒数 2027-06-07|高考" },
                new List<string> { "2026-05-01|晚", "每年 01-01|新年", "2026-01-05|早" });
            Check(lines, ref fails, "三方合并 去重+排序(倒数/每年/一次性)",
                m5.Count == 4 && m5[0] == "倒数 2027-06-07|高考" && m5[1] == "每年 01-01|新年"
                && m5[2] == "2026-01-05|早" && m5[3] == "2026-05-01|晚",
                string.Join(",", m5.ToArray()));
            Check(lines, ref fails, "SameSet 忽略顺序/重复", FeishuSync.SameSet(
                new List<string> { "a", "b" }, new List<string> { "b", "a", "a" })
                && !FeishuSync.SameSet(new List<string> { "a", "b" }, new List<string> { "a", "c" }), "");
            Check(lines, ref fails, "同步摘要 一次性+时间+提前",
                FeishuSync.DescribeLine("提前 3 2026-11-05|15:00 例会") == "2026-11-05 提前3天 15:00 例会",
                FeishuSync.DescribeLine("提前 3 2026-11-05|15:00 例会"));
            Check(lines, ref fails, "同步摘要 农历/倒数",
                FeishuSync.DescribeLine("农历 08-15|妈妈生日") == "农历每年 08-15 妈妈生日"
                && FeishuSync.DescribeLine("倒数 2027-06-07|高考") == "倒数日 2027-06-07 高考",
                FeishuSync.DescribeLine("农历 08-15|妈妈生日") + "/" + FeishuSync.DescribeLine("倒数 2027-06-07|高考"));
            Check(lines, ref fails, "同步摘要 跨天",
                FeishuSync.DescribeLine("2026-01-01 2026-01-05|出差") == "2026-01-01 至 2026-01-05 出差",
                FeishuSync.DescribeLine("2026-01-01 2026-01-05|出差"));
            string snapTmp = Path.Combine(Path.GetTempPath(), "chinaclock-selftest-snap.txt");
            List<string> snapIn = new List<string>();
            snapIn.Add("2026-01-01|A");
            snapIn.Add("每年 01-01|新年");
            FeishuSync.SaveSnapshotTo(snapTmp, snapIn, "appTest");
            List<string> snapBack = FeishuSync.LoadSnapshotFrom(snapTmp, "appTest");
            Check(lines, ref fails, "快照保存/加载往返",
                snapBack.Count == 2 && snapBack[0] == "2026-01-01|A" && snapBack[1] == "每年 01-01|新年",
                snapBack.Count.ToString());
            Check(lines, ref fails, "快照 换表作废", FeishuSync.LoadSnapshotFrom(snapTmp, "appOther").Count == 0, "");
            try { File.Delete(snapTmp); } catch { }

            // ---- 三次复审修复回归（S01/S03/S04/S06/S07）----

            // S01 卡片保存的基线三方合并：只删"用户见过且改完不要了"的行，
            // 窗口打开期间的外部同日新增必须保留
            {
                string agendaDirT3 = Path.Combine(Path.GetTempPath(), "chinaclock-selftest-s01");
                Directory.CreateDirectory(agendaDirT3);
                string agendaFileT3 = Path.Combine(agendaDirT3, "agenda.txt");
                File.WriteAllLines(agendaFileT3, new[] { "# 头", "2026-12-01|15:00 A" });
                AgendaStore.Reload();
                // 模拟：编辑器打开时只有 A（基线），随后外部新增同日 B
                var baselineT3 = new HashSet<string> { "2026-12-01|15:00 A" };
                File.AppendAllText(agendaFileT3, Environment.NewLine + "2026-12-01|09:00 B" + Environment.NewLine);
                // 保存：用户把 A 改名为 A2（未动 B）→ 结果应同时有 A2 与 B
                List<string> rawT3 = new List<string>(File.ReadAllLines(agendaFileT3));
                var targetT3 = new HashSet<string> { "2026-12-01|16:00 A2" };
                var keptT3 = new List<string>();
                foreach (string l in rawT3)
                {
                    string t = l.Trim();
                    if (t.Length == 0 || t.StartsWith("#")) { keptT3.Add(l); continue; }
                    string c = AgendaStore.CanonicalLine(t);
                    if (baselineT3.Contains(c) && !targetT3.Contains(c)) continue; // 用户删掉的旧行
                    keptT3.Add(l);
                }
                foreach (string c in targetT3) if (!keptT3.Contains(c)) keptT3.Add(c);
                Check(lines, ref fails, "S01 基线合并 外部同日新增保留+改名生效",
                    keptT3.Contains("2026-12-01|09:00 B") && keptT3.Contains("2026-12-01|16:00 A2")
                    && !keptT3.Contains("2026-12-01|15:00 A"),
                    string.Join(" / ", keptT3.ToArray()));
                try { Directory.Delete(agendaDirT3, true); } catch { }
            }

            // S03 pending 恢复：快照写失败后的共同基线必须可恢复——用 pending 内容
            // 作为基线时，远端删除不会把条目复活（旧基线会复活）
            {
                List<string> pendingT3 = new List<string> { "2026-12-01|A", "2026-12-02|B" };
                List<string> withPending = FeishuSync.Merge(pendingT3, pendingT3, new List<string>());
                List<string> withOld = FeishuSync.Merge(new List<string> { "2026-12-01|A" }, pendingT3, new List<string>());
                Check(lines, ref fails, "S03 pending 基线恢复后远端删除不复活",
                    withPending.Count == 0 && withOld.Count == 1 && withOld.Contains("2026-12-02|B"),
                    withPending.Count + "/" + withOld.Count);
            }

            // S04 未解析行不参与删除推导：同步域只认可解析行
            Check(lines, ref fails, "S04 未解析行保留原文不参与身份",
                AgendaStore.CanonicalLine("每年 02-31|Unfinished") == "每年 02-31|Unfinished"
                && AgendaStore.ParseLine("每年 02-31|Unfinished") == null, "");

            // S06 上界附近的节假日名不再越界（2100-05-02 劳动节第二天）
            string badgeT3 = null; string badgeErrT3 = null;
            try { badgeT3 = CalendarData.BadgeReason(new DateTime(2100, 5, 2), "休", null); }
            catch (Exception ex) { badgeErrT3 = ex.GetType().Name; }
            Check(lines, ref fails, "S06 2100上界 节假日名不越界",
                badgeErrT3 == null && badgeT3 == "劳动节", badgeErrT3 ?? badgeT3);

            // S07 实例身份：同一实际目录的不同写法必须得到同一个名字
            Check(lines, ref fails, "S07 实例身份 目录规范化后一致",
                AgendaStore.NormalizeDir("C:\\A\\") == AgendaStore.NormalizeDir("C:\\A"), "");

            // ---- 二次复审修复回归（R02/R03/R04）----

            // R04 农历提前：春节前查询腊月，从今天所属农历年（上一年）起扫
            DateTime la15;
            bool laOk = AgendaStore.TryNextLunarOccurrence(new DateTime(2027, 1, 19), 12, 15, out la15);
            DateTime laExpect = CalendarData.LunarDate(2026, 12, 15);
            Check(lines, ref fails, "农历提前 春节前从所属农历年起扫",
                laOk && la15 == laExpect && la15 >= new DateTime(2027, 1, 19) && la15 < new DateTime(2027, 2, 1),
                la15.ToString("yyyy-MM-dd") + " expect " + laExpect.ToString("yyyy-MM-dd"));
            // R04 过期缓存：同一农历键换查询日必须重算（2027 春节 → 2028 春节）
            DateTime cnyWarm, cnyLater;
            bool cnyW = AgendaStore.TryNextLunarOccurrence(new DateTime(2027, 1, 1), 1, 1, out cnyWarm);
            bool cnyL = AgendaStore.TryNextLunarOccurrence(new DateTime(2027, 12, 27), 1, 1, out cnyLater);
            Check(lines, ref fails, "农历提前 换查询日缓存重算",
                cnyW && cnyWarm == new DateTime(2027, 2, 6) && cnyL && cnyLater == new DateTime(2028, 1, 26),
                cnyWarm.ToString("yyyy-MM-dd") + "/" + cnyLater.ToString("yyyy-MM-dd"));

            // R03 身份规范化：别名/不补零与中文规范形同身份；远端删除两轮不复活
            List<string> aliasCanon = AgendaStore.CanonicalLines(new List<string> { "yearly 5-20|A", "每年 05-20|A" });
            Check(lines, ref fails, "同步身份 别名规范化去重", aliasCanon.Count == 1 && aliasCanon[0] == "每年 05-20|A",
                aliasCanon.Count > 0 ? aliasCanon[0] : "");
            List<string> revR1 = FeishuSync.Merge(new List<string> { "yearly 5-20|A" },
                new List<string> { "每年 05-20|A" }, new List<string>());
            List<string> revR2 = FeishuSync.Merge(revR1, revR1, new List<string>());
            Check(lines, ref fails, "同步身份 远端删除两轮不复活(别名)",
                revR1.Count == 1 && revR1[0] == "每年 05-20|A" && revR2.Count == 0,
                string.Join(",", revR2.ToArray()));
            string snapT2 = Path.Combine(Path.GetTempPath(), "chinaclock-selftest-snap2.txt");
            FeishuSync.SaveSnapshotTo(snapT2, new List<string> { "yearly 5-20|B" }, "appT2");
            List<string> snapCanon = FeishuSync.LoadSnapshotFrom(snapT2, "appT2");
            Check(lines, ref fails, "快照 旧别名行加载时迁移规范形",
                snapCanon.Count == 1 && snapCanon[0] == "每年 05-20|B", snapCanon.Count > 0 ? snapCanon[0] : "");
            try { File.Delete(snapT2); } catch { }

            // R02 读取失败/边界查询不抛：底层农历范围外的 Has 按不发生返回
            bool edgeHasOk = false; string edgeHasErr = "";
            try { edgeHasOk = !AgendaStore.Has(new DateTime(1901, 1, 15)); }
            catch (Exception ex) { edgeHasErr = ex.GetType().Name; }
            Check(lines, ref fails, "查询 农历范围外 Has 不抛异常", edgeHasOk, edgeHasErr);

            // ---- 审查 b208f34 修复回归（T01/T06/T07/T08/T10/T13/T14）----

            // T01/T14 管理器行级合并：删除/编辑/新增只动目标行，注释与坏行原样保留
            var rawM = new List<string> { "# 头注释", "2026-01-01|A", "坏行", "2026-02-01|B" };
            var editsM = new List<AgendaStore.ManagerEdit>
            {
                new AgendaStore.ManagerEdit { OrigLine = "2026-01-01|A", Item = null },  // 删除
                new AgendaStore.ManagerEdit { OrigLine = "2026-02-01|B",
                    Item = AgendaStore.ParseLine("2026-02-01|15:00 B改") },              // 编辑
                new AgendaStore.ManagerEdit { OrigLine = null,
                    Item = AgendaStore.ParseLine("2026-03-01|C") },                      // 新增
            };
            List<string> conflictsM;
            List<string> nextM = AgendaStore.MergeManagerEdits(rawM, editsM, out conflictsM);
            Check(lines, ref fails, "管理器行级合并 删改增+注释坏行保留",
                nextM.Count == 4 && nextM[0] == "# 头注释" && nextM[1] == "坏行"
                && nextM[2] == "2026-02-01|15:00 B改" && nextM[3] == "2026-03-01|C"
                && conflictsM.Count == 0,
                string.Join(" / ", nextM.ToArray()));

            // T01 冲突：原始行已被外部改动 → 记入 conflicts，编辑按新增追加（确认后）
            var rawC = new List<string> { "2026-01-01|A外部改" };
            var editsC = new List<AgendaStore.ManagerEdit>
            {
                new AgendaStore.ManagerEdit { OrigLine = "2026-01-01|A", Item = AgendaStore.ParseLine("2026-01-01|A本窗版") },
            };
            List<string> conflictsC;
            List<string> nextC = AgendaStore.MergeManagerEdits(rawC, editsC, out conflictsC);
            Check(lines, ref fails, "管理器行级合并 原始行被外部改动=冲突+追加",
                conflictsC.Count == 1 && conflictsC[0] == "2026-01-01|A"
                && nextC.Contains("2026-01-01|A外部改") && nextC.Contains("2026-01-01|A本窗版"),
                string.Join(" / ", nextC.ToArray()));

            // T01 删除落空：原始行已被外部删除 → 无事可做、不算冲突、不复活
            var editsD = new List<AgendaStore.ManagerEdit>
            {
                new AgendaStore.ManagerEdit { OrigLine = "2026-01-01|A已不在", Item = null },
            };
            List<string> conflictsD;
            List<string> nextD = AgendaStore.MergeManagerEdits(rawC, editsD, out conflictsD);
            Check(lines, ref fails, "管理器行级合并 外部已删=不复活不冲突",
                conflictsD.Count == 0 && nextD.Count == 1 && nextD[0] == "2026-01-01|A外部改", "");

            // T14 连续保存：第二轮无编辑时文件内容不再被重建，历史行持续保留
            var editsNone = new List<AgendaStore.ManagerEdit>();
            List<string> conflictsE;
            List<string> nextE = AgendaStore.MergeManagerEdits(nextM, editsNone, out conflictsE);
            Check(lines, ref fails, "管理器行级合并 连续保存第二轮不丢历史行",
                nextE.Count == nextM.Count && nextE.Contains("坏行") && nextE.Contains("# 头注释"), "");

            // T06 Copy 必须携带 AdvanceDays（此前提前 3 天的发生记录变 0）
            AgendaItem advCopy = AgendaStore.ParseLine("提前 3 2027-06-07|高考");
            Check(lines, ref fails, "提前提醒 Copy 保留 AdvanceDays",
                advCopy != null && advCopy.Copy(advCopy.Date).AdvanceDays == 3,
                advCopy == null ? "(null)" : advCopy.Copy(advCopy.Date).AdvanceDays.ToString());

            // T06 农历每年提前量：下一次农历 08-15 = 2027-09-15（2026 中秋已过）
            DateTime lunarOcc;
            Check(lines, ref fails, "提前提醒 农历每年推算下一次发生日",
                AgendaStore.TryNextLunarOccurrence(new DateTime(2026, 11, 29), 8, 15, out lunarOcc)
                && lunarOcc == new DateTime(2027, 9, 15),
                lunarOcc.ToString("yyyy-MM-dd"));

            // T10 02-29 每年：下一个合法发生日是 2028-02-29；02-31/04-31 解析直接拒绝
            DateTime feb29;
            Check(lines, ref fails, "日期校验 每年02-29顺延到2028",
                AgendaStore.TryNextSolarOccurrence(new DateTime(2026, 11, 29), 2, 29, out feb29)
                && feb29 == new DateTime(2028, 2, 29),
                feb29.ToString("yyyy-MM-dd"));
            Check(lines, ref fails, "日期校验 每年02-31拒绝", AgendaStore.ParseLine("每年 02-31|不可能") == null, "");
            Check(lines, ref fails, "日期校验 每年04-31拒绝", AgendaStore.ParseLine("每年 04-31|不可能") == null, "");
            Check(lines, ref fails, "日期校验 每年02-29接受", AgendaStore.ParseLine("每年 02-29|闰年生日") != null, "");

            // T10 农历范围边界：底层支持范围外的日期降级显示而不抛异常
            bool edgeOk = true; string edgeDetail = "";
            try
            {
                CalendarData.DayInfo lo = CalendarData.Get(new DateTime(1901, 1, 15));
                CalendarData.DayInfo hi = CalendarData.Get(new DateTime(2100, 6, 10));
                if (lo == null || hi == null) { edgeOk = false; edgeDetail = "null"; }
            }
            catch (Exception ex) { edgeOk = false; edgeDetail = ex.GetType().Name; }
            Check(lines, ref fails, "日期校验 农历范围外降级不抛异常", edgeOk, edgeDetail);

            // T08 闰月：2025 闰六月——07-25 闰六月初一、07-26 小字=初二、08-01 闰六月初八
            //（此前序号归一漏了等于闰月的月份，闰月整月小字固定为月名）
            Check(lines, ref fails, "闰月 2025-07-25 = 闰六月初一",
                CalendarData.Get(new DateTime(2025, 7, 25)).LunarFullText == "闰六月初一",
                CalendarData.Get(new DateTime(2025, 7, 25)).LunarFullText);
            Check(lines, ref fails, "闰月 2025-07-26 小字 = 初二",
                CalendarData.Get(new DateTime(2025, 7, 26)).LunarText == "初二",
                CalendarData.Get(new DateTime(2025, 7, 26)).LunarText);
            Check(lines, ref fails, "闰月 2025-08-01 = 闰六月初八",
                CalendarData.Get(new DateTime(2025, 8, 1)).LunarFullText == "闰六月初八",
                CalendarData.Get(new DateTime(2025, 8, 1)).LunarFullText);
            Check(lines, ref fails, "闰月 2025-06-25 = 六月初一(非闰)",
                CalendarData.Get(new DateTime(2025, 6, 25)).LunarFullText == "六月初一",
                CalendarData.Get(new DateTime(2025, 6, 25)).LunarFullText);

            // T13 持久化日期与区域设置无关（th-TH 佛历会把 2027 写成 2570）
            {
                CultureInfo saved5 = CultureInfo.CurrentCulture;
                try
                {
                    CultureInfo.CurrentCulture = new CultureInfo("th-TH");
                    AgendaItem thIt = AgendaStore.ParseLine("2027-06-01|测试");
                    Check(lines, ref fails, "区域设置 th-TH 下落盘日期仍为公历",
                        thIt != null && AgendaStore.BuildLine(thIt) == "2027-06-01|测试",
                        thIt == null ? "(null)" : AgendaStore.BuildLine(thIt));
                }
                catch (Exception ex)
                {
                    Check(lines, ref fails, "区域设置 th-TH 下落盘日期仍为公历", false, ex.Message);
                }
                finally { CultureInfo.CurrentCulture = saved5; }
            }


            // 应用图标（logo）：多尺寸 ICO 帧结构与可解码性
            byte[] icoBytes = AppIcon.BuildIcoBytes();
            int frameCount = BitConverter.ToUInt16(icoBytes, 4);
            Check(lines, ref fails, "应用图标 帧数=6", frameCount == 6, frameCount.ToString());
            bool framesOk = frameCount == 6;
            if (framesOk)
            {
                int[] wantW = { 16, 20, 24, 32, 48, 64 };
                for (int i = 0; i < frameCount; i++)
                {
                    int e = 6 + 16 * i;
                    int fw = icoBytes[e] == 0 ? 256 : icoBytes[e];
                    int fh = icoBytes[e + 1] == 0 ? 256 : icoBytes[e + 1];
                    int dataLen = (int)BitConverter.ToUInt32(icoBytes, e + 8);
                    int dataOff = (int)BitConverter.ToUInt32(icoBytes, e + 12);
                    bool png = dataLen > 8 && icoBytes[dataOff] == 0x89 && icoBytes[dataOff + 1] == 0x50
                        && icoBytes[dataOff + 2] == 0x4E && icoBytes[dataOff + 3] == 0x47;
                    if (fw != wantW[i] || fh != wantW[i] || !png) framesOk = false;
                }
            }
            Check(lines, ref fails, "应用图标 各帧尺寸/PNG签名", framesOk, "");
            using (Icon testIcon = new Icon(new MemoryStream(icoBytes)))
                Check(lines, ref fails, "应用图标 可解码", testIcon.Width > 0 && testIcon.Height > 0,
                    testIcon.Width + "x" + testIcon.Height);

            lines.Add("");
            lines.Add(fails == 0 ? "RESULT: ALL PASS (" + lines.Count + " checks)" : "RESULT: " + fails + " FAILURES");
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest-result.txt");
            File.WriteAllText(path, string.Join("\r\n", lines.ToArray()));
            Environment.ExitCode = fails == 0 ? 0 : 1;
        }

        private static void Check(List<string> lines, ref int fails, string name, bool ok, string detail)
        {
            if (!ok) fails++;
            lines.Add((ok ? "[PASS] " : "[FAIL] ") + name + (ok || detail.Length == 0 ? "" : "  -> 实际: " + detail));
        }
    }

    // ============================ 设置 ============================

    // settings.ini（%APPDATA%\ChinaClock\settings.ini），零依赖 key=value；
    // 各窗体直接读静态字段，设置窗保存后立即生效
    internal static class Settings
    {
        public static bool ShowSeconds = true;
        public static bool ShowWeekday = true;
        public static bool ShowDateLine = true;
        public static string CustomTimeFormat = "";  // 非空时优先生效（DateTime 格式串）
        public static string MainTzId = "China Standard Time"; // 主时区（F3）：时钟/日历/提醒跟随；特殊值 "Local"=跟随本机
        public static bool ShowSecondClock = false;  // 第二时区双时钟（A3）
        public static string SecondTzId = "UTC";     // Windows 时区 Id
        public static string SecondTzLabel = "UTC";
        public static bool ShowWeekNumbers = false;  // 日历左侧周数列（B2）
        public static bool ShowLocalClock = true;    // 本机时间行（F2）：本机时区≠主时区时显示（一致自动隐藏）
        public static int ThemeMode = 0;             // 0=跟随系统 1=浅色 2=深色（C1）
        public static string Accent = "#4472C4";     // 强调色（C3）
        public static bool AutoFetchHolidays = true; // B1：每日自动更新假日数据
        public static string HolidaysFetchedAt = "";
        public static int ClickActionLeft = 0;       // 时钟左键单击：0=日历面板 1=设置 2=新建日程 3=无（A6）
        public static int ClickActionMiddle = 1;     // 时钟中键：0=无 1=设置 2=新建日程 3=日历面板
        public static int RemindAdvanceMinutes = 0;  // 日程到点提醒提前量（分钟，0=到点才提醒）
        public static bool HotkeyEnabled = true;     // 全局热键 Ctrl+Alt+C 开/关日历面板
        public static int PanelX = -1, PanelY = -1;  // 日历面板记忆位置（-1=自动锚在时钟旁；拖动头部后记录）
        // 飞书多端同步（B10）：App Secret 经 DPAPI 加密后存 FeishuSecretEnc（明文不落盘）
        public static bool FeishuEnabled = false;
        public static string FeishuAppId = "";
        public static string FeishuSecretEnc = "";
        public static string FeishuTableApp = "";   // 多维表格 app_token
        public static string FeishuTableId = "";
        public static string FeishuDocUrl = "";     // 表格打开链接（手机端入口）
        public static int FeishuPollMinutes = 2;    // 轮询间隔（分钟，1/2/5/10）
        public static string FeishuLastSync = "";

        // 数据目录与 AgendaStore 同源（CHINA_CLOCK_DATA_DIR 可整体指向独立目录，审查 T15）
        public static readonly string FilePath = Path.Combine(AgendaStore.DataDir, "settings.ini");

        public static void Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return;
                foreach (string raw in File.ReadAllLines(FilePath))
                {
                    int i = raw.IndexOf('=');
                    if (i <= 0) continue;
                    string k = raw.Substring(0, i).Trim();
                    string v = raw.Substring(i + 1).Trim();
                    switch (k)
                    {
                        case "ShowSeconds": ShowSeconds = GetBool(v, ShowSeconds); break;
                        case "ShowWeekday": ShowWeekday = GetBool(v, ShowWeekday); break;
                        case "ShowDateLine": ShowDateLine = GetBool(v, ShowDateLine); break;
                        case "CustomTimeFormat": CustomTimeFormat = v; break;
                        case "MainTzId": if (v.Length > 0) MainTzId = v; break;
                        case "ShowSecondClock": ShowSecondClock = GetBool(v, ShowSecondClock); break;
                        case "SecondTzId": if (v.Length > 0) SecondTzId = v; break;
                        case "SecondTzLabel": SecondTzLabel = v; break;
                        case "ShowWeekNumbers": ShowWeekNumbers = GetBool(v, ShowWeekNumbers); break;
                        case "ShowLocalClock": ShowLocalClock = GetBool(v, ShowLocalClock); break;
                        case "ThemeMode": ThemeMode = GetInt(v, ThemeMode); break;
                        case "Accent": if (v.Length > 0) Accent = v; break;
                        case "AutoFetchHolidays": AutoFetchHolidays = GetBool(v, AutoFetchHolidays); break;
                        case "HolidaysFetchedAt": HolidaysFetchedAt = v; break;
                        case "ClickActionLeft": ClickActionLeft = GetInt(v, ClickActionLeft); break;
                        case "ClickActionMiddle": ClickActionMiddle = GetInt(v, ClickActionMiddle); break;
                        case "RemindAdvanceMinutes": RemindAdvanceMinutes = GetInt(v, RemindAdvanceMinutes); break;
                        case "HotkeyEnabled": HotkeyEnabled = GetBool(v, HotkeyEnabled); break;
                        case "PanelX": PanelX = GetInt(v, PanelX); break;
                        case "PanelY": PanelY = GetInt(v, PanelY); break;
                        case "FeishuEnabled": FeishuEnabled = GetBool(v, FeishuEnabled); break;
                        case "FeishuAppId": FeishuAppId = v; break;
                        case "FeishuSecretEnc": FeishuSecretEnc = v; break;
                        case "FeishuTableApp": FeishuTableApp = v; break;
                        case "FeishuTableId": FeishuTableId = v; break;
                        case "FeishuDocUrl": FeishuDocUrl = v; break;
                        case "FeishuPollMinutes": FeishuPollMinutes = GetInt(v, FeishuPollMinutes); break;
                        case "FeishuLastSync": FeishuLastSync = v; break;
                    }
                }
            }
            catch { }
        }

        // 解密缓存：轮询频繁，避免每次都做 DPAPI 解密
        private static string _secretCache, _secretCacheFrom;
        public static string FeishuSecret
        {
            get
            {
                if (FeishuSecretEnc.Length == 0) return "";
                if (_secretCacheFrom == FeishuSecretEnc && _secretCache != null) return _secretCache;
                _secretCache = DpCred.Unprotect(FeishuSecretEnc);
                _secretCacheFrom = FeishuSecretEnc;
                return _secretCache;
            }
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                List<string> lines = new List<string>();
                lines.Add("ShowSeconds=" + ShowSeconds);
                lines.Add("ShowWeekday=" + ShowWeekday);
                lines.Add("ShowDateLine=" + ShowDateLine);
                lines.Add("CustomTimeFormat=" + CustomTimeFormat);
                lines.Add("MainTzId=" + MainTzId);
                lines.Add("ShowSecondClock=" + ShowSecondClock);
                lines.Add("SecondTzId=" + SecondTzId);
                lines.Add("SecondTzLabel=" + SecondTzLabel);
                lines.Add("ShowWeekNumbers=" + ShowWeekNumbers);
                lines.Add("ShowLocalClock=" + ShowLocalClock);
                lines.Add("ThemeMode=" + ThemeMode);
                lines.Add("Accent=" + Accent);
                lines.Add("AutoFetchHolidays=" + AutoFetchHolidays);
                lines.Add("HolidaysFetchedAt=" + HolidaysFetchedAt);
                lines.Add("ClickActionLeft=" + ClickActionLeft);
                lines.Add("ClickActionMiddle=" + ClickActionMiddle);
                lines.Add("RemindAdvanceMinutes=" + RemindAdvanceMinutes);
                lines.Add("HotkeyEnabled=" + HotkeyEnabled);
                lines.Add("PanelX=" + PanelX);
                lines.Add("PanelY=" + PanelY);
                lines.Add("FeishuEnabled=" + FeishuEnabled);
                lines.Add("FeishuAppId=" + FeishuAppId);
                lines.Add("FeishuSecretEnc=" + FeishuSecretEnc);
                lines.Add("FeishuTableApp=" + FeishuTableApp);
                lines.Add("FeishuTableId=" + FeishuTableId);
                lines.Add("FeishuDocUrl=" + FeishuDocUrl);
                lines.Add("FeishuPollMinutes=" + FeishuPollMinutes);
                lines.Add("FeishuLastSync=" + FeishuLastSync);
                File.WriteAllLines(FilePath, lines.ToArray());
            }
            catch { }
        }

        private static bool GetBool(string v, bool fallback) { bool b; return bool.TryParse(v, out b) ? b : fallback; }
        private static int GetInt(string v, int fallback) { int i; return int.TryParse(v, out i) ? i : fallback; }

    // 恢复默认设置（只动 settings.ini 对应项；agenda.txt/holidays.txt 用户数据
    // 与飞书同步配置不受影响）
    public static void ResetToDefaults()
        {
            ShowSeconds = true;
            ShowWeekday = true;
            ShowDateLine = true;
            CustomTimeFormat = "";
            MainTzId = "China Standard Time";
            ShowSecondClock = false;
            SecondTzId = "UTC";
            SecondTzLabel = "UTC";
            ShowWeekNumbers = false;
            ShowLocalClock = true;
            ThemeMode = 0;
            Accent = "#4472C4";
            AutoFetchHolidays = true;
            HolidaysFetchedAt = "";
            ClickActionLeft = 0;
            ClickActionMiddle = 1;
            RemindAdvanceMinutes = 0;
            HotkeyEnabled = true;
            PanelX = -1;
            PanelY = -1;
            Save();
        }
    }

    // ============================ 配置备份 ============================

    // A9：settings/holidays/agenda 三段配置打包成单个文本备份（可自行编辑、存档、
    // 迁移机器）；导入时逐段还原对应文件并热刷新（时区/主题/日程即刻生效）。
    // 解析为纯函数，--selftest 覆盖往返。
    internal static class ConfigBundle
    {
        private const string HeaderMark = "# ChinaClock 配置备份";

        public static void Export(string path)
        {
            CalendarData.EnsureOverrideFile();
            AgendaStore.EnsureFile();
            var sb = new StringBuilder();
            sb.AppendLine(HeaderMark + " v1");
            sb.AppendLine("[settings]");
            sb.AppendLine(File.Exists(Settings.FilePath) ? File.ReadAllText(Settings.FilePath) : "");
            sb.AppendLine("[holidays]");
            sb.AppendLine(File.Exists(CalendarData.OverrideFilePath) ? File.ReadAllText(CalendarData.OverrideFilePath) : "");
            sb.AppendLine("[agenda]");
            sb.AppendLine(File.Exists(AgendaStore.FilePath) ? File.ReadAllText(AgendaStore.FilePath) : "");
            File.WriteAllText(path, sb.ToString());
        }

        // 解析备份文本 → 段名到内容（段内容保留原始行、裁掉首尾空行）。
        // 无文件头或无任何段返回 null
        internal static Dictionary<string, string> Parse(string bundle)
        {
            if (bundle == null || !bundle.Contains(HeaderMark)) return null;
            var secs = new Dictionary<string, string>();
            string cur = null;
            foreach (string raw in bundle.Replace("\r\n", "\n").Split('\n'))
            {
                string t = raw.Trim();
                if (t.Length >= 3 && t[0] == '[' && t[t.Length - 1] == ']')
                {
                    cur = t.Substring(1, t.Length - 2);
                    if (!secs.ContainsKey(cur)) secs[cur] = "";
                    continue;
                }
                if (cur == null) continue;
                if (secs[cur].Length > 0) secs[cur] += "\r\n";
                secs[cur] += raw.TrimEnd('\r');
            }
            foreach (string k in new List<string>(secs.Keys))
                secs[k] = secs[k].Trim();
            return secs.Count > 0 ? secs : null;
        }

        // 还原备份：至少需要 settings 段。成功后热刷新（设置/节假日覆盖/日程缓存）
        public static bool Import(string path)
        {
            var secs = Parse(File.ReadAllText(path));
            if (secs == null || !secs.ContainsKey("settings")) return false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Settings.FilePath));
                Directory.CreateDirectory(Path.GetDirectoryName(CalendarData.OverrideFilePath));
                Directory.CreateDirectory(Path.GetDirectoryName(AgendaStore.FilePath));
                File.WriteAllText(Settings.FilePath, secs["settings"] + "\r\n");
                if (secs.ContainsKey("holidays")) File.WriteAllText(CalendarData.OverrideFilePath, secs["holidays"] + "\r\n");
                if (secs.ContainsKey("agenda")) File.WriteAllText(AgendaStore.FilePath, secs["agenda"] + "\r\n");
                Settings.Load();
                CalendarData.ReloadOverrides();
                AgendaStore.Reload();
                return true;
            }
            catch { return false; }
        }
    }

    // ============================ 面板配色 ============================

    // C1 深色模式 / C3 强调色：浅色、深色两套基础色；选中/高亮底色由
    // 强调色与背景混合而来，换强调色自动跟随
    internal sealed class PanelPalette
    {
        public bool Dark;
        public Color Back, Border, Text, Sub, Red, Blue, Good, Accent, Dim, DimSub, SubLunar,
            SelBg, Hover, BtnBg, BtnHot, RestBg, RestFg, WorkBg, WorkFg, Dot;

        public static PanelPalette Load()
        {
            bool dark;
            if (Settings.ThemeMode == 1) dark = false;
            else if (Settings.ThemeMode == 2) dark = true;
            else dark = !SystemThemeLight();

            PanelPalette p = new PanelPalette();
            p.Dark = dark;
            p.Accent = ParseAccent();
            if (!dark)
            {
                p.Back = Color.White;
                p.Border = Color.FromArgb(226, 226, 226);
                p.Text = Color.FromArgb(51, 51, 51);
                p.Sub = Color.FromArgb(107, 107, 107);
                p.Red = Color.FromArgb(224, 72, 62);
                p.Blue = Color.FromArgb(58, 123, 213);
                p.Good = Color.FromArgb(34, 139, 74);
                p.Dim = Color.FromArgb(205, 205, 205);
                p.DimSub = Color.FromArgb(222, 222, 222);
                p.SubLunar = Color.FromArgb(166, 166, 166);
                p.Hover = Color.FromArgb(228, 231, 236);
                p.BtnBg = Color.FromArgb(243, 244, 246);
                p.BtnHot = Color.FromArgb(228, 231, 236);
                p.RestBg = Color.FromArgb(253, 236, 234);
                p.RestFg = Color.FromArgb(224, 72, 62);
                p.WorkBg = Color.FromArgb(255, 243, 224);
                p.WorkFg = Color.FromArgb(230, 126, 34);
                p.Dot = Color.FromArgb(230, 126, 34);
            }
            else
            {
                p.Back = Color.FromArgb(32, 32, 32);
                p.Border = Color.FromArgb(64, 64, 64);
                p.Text = Color.FromArgb(235, 235, 235);
                p.Sub = Color.FromArgb(156, 156, 156);
                p.Red = Color.FromArgb(240, 98, 88);
                p.Blue = Color.FromArgb(110, 160, 225);
                p.Good = Color.FromArgb(112, 190, 128);
                // 弱化层级曾几乎不可读/相互重合（84/74/150），整体提亮拉开与 Sub 的差距
                p.Dim = Color.FromArgb(104, 104, 104);
                p.DimSub = Color.FromArgb(88, 88, 88);
                p.SubLunar = Color.FromArgb(136, 136, 136);
                p.Hover = Color.FromArgb(54, 56, 60);
                p.BtnBg = Color.FromArgb(48, 49, 52);
                p.BtnHot = Color.FromArgb(62, 64, 68);
                p.RestBg = Color.FromArgb(84, 46, 44);
                p.RestFg = Color.FromArgb(242, 122, 112);
                p.WorkBg = Color.FromArgb(92, 66, 34);
                p.WorkFg = Color.FromArgb(238, 168, 84);
                p.Dot = Color.FromArgb(238, 168, 84);
            }
            p.SelBg = Blend(p.Back, p.Accent, dark ? 0.32f : 0.14f);
            return p;
        }

        public static bool SystemThemeLight()
        {
            bool light = true;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k != null ? k.GetValue("SystemUsesLightTheme") : null;
                    if (v is int) light = (int)v == 1;
                }
            }
            catch { }
            return light;
        }

        private static Color ParseAccent()
        {
            try { return ColorTranslator.FromHtml(Settings.Accent); }
            catch { return Color.FromArgb(68, 114, 196); }
        }

        public static Color Blend(Color a, Color b, float t)
        {
            return Color.FromArgb(
                (int)Math.Round(a.R + (b.R - a.R) * t),
                (int)Math.Round(a.G + (b.G - a.G) * t),
                (int)Math.Round(a.B + (b.B - a.B) * t));
        }
    }

    // 公共自绘小工具：圆角路径（原 CalendarPanel / AgendaEditor / RoundButton 三处重复实现，收敛到一处）
    internal static class UiDraw
    {
        public static GraphicsPath RoundedPath(Rectangle r, int rad)
        {
            var p = new GraphicsPath();
            int d = rad * 2;
            if (d < 2 || r.Width < d || r.Height < d) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d - 1, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d - 1, r.Bottom - d - 1, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d - 1, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // 双缓冲 Panel：悬停/滚动频繁重绘时避免"擦背景→重绘"两段式闪烁
    internal sealed class DbPanel : Panel
    {
        public DbPanel() { DoubleBuffered = true; }
    }

    // ============================ 假日数据源 ============================

    // B1：从 NateScarlet/holiday-cn（依据国务院公告整理的调休数据）拉取当年+次年
    // 休/班数据。jsDelivr/raw 多镜像逐个尝试，成功后写本地缓存；离线时用缓存，
    // 连缓存都没有时退回内置规则。角标优先级：holidays.txt 手动 > 在线 > 内置。
    internal static class HolidayFeed
    {
        public static Dictionary<DateTime, string> Data;  // null=尚未加载
        public static DateTime? LastFetch;
        private static bool _fetching;

        public static readonly string CachePath = Path.Combine(AgendaStore.DataDir, "holidays-cache.txt");

        private static readonly string[] Mirrors =
        {
            "https://cdn.jsdelivr.net/gh/NateScarlet/holiday-cn@master/{0}.json",
            "https://fastly.jsdelivr.net/gh/NateScarlet/holiday-cn@master/{0}.json",
            "https://raw.githubusercontent.com/NateScarlet/holiday-cn/master/{0}.json",
        };

        // 启动时用缓存先行（离线也有角标）；缓存 v2 格式 "yyyy-MM-dd|休|节日名"
        public static void LoadCache()
        {
            try
            {
                if (!File.Exists(CachePath)) return;
                var dict = new Dictionary<DateTime, string>();
                var names = new Dictionary<DateTime, string>();
                foreach (string raw in File.ReadAllLines(CachePath))
                {
                    string line = raw.Trim();
                    string[] parts = line.Split('|');
                    if (parts.Length < 2) continue;
                    DateTime d;
                    if (!DateTime.TryParseExact(parts[0], "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) continue;
                    dict[d.Date] = parts[1] == "班" ? "班" : "休";
                    if (parts.Length >= 3 && parts[2].Length > 0 && !names.ContainsKey(d.Date)) names[d.Date] = parts[2];
                }
                if (dict.Count > 0) { Data = dict; CalendarData.SetOnlineData(dict, names); }
            }
            catch { }
        }

        public static void FetchAsync(Action<bool> done)
        {
            if (_fetching) return;
            _fetching = true;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok = false;
                try { ok = FetchOnce(); } catch { }
                _fetching = false;
                if (done != null) done(ok);
            });
        }

        public static bool FetchOnce()
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | ServicePointManager.SecurityProtocol; }
            catch { }
            int y = DateTime.Now.Year;
            var merged = new Dictionary<DateTime, string>();
            var mergedNames = new Dictionary<DateTime, string>();
            foreach (int yy in new[] { y, y + 1 })
                foreach (string tpl in Mirrors)
                {
                    string json = HttpGet(string.Format(tpl, yy), 8000);
                    if (json == null) continue;
                    var part = CalendarData.ParseHolidayCn(json, mergedNames);
                    if (part.Count == 0) continue;
                    foreach (KeyValuePair<DateTime, string> kv in part) merged[kv.Key] = kv.Value;
                    break; // 该年成功即尝试下一年
                }
            if (merged.Count == 0) return false;

            Data = merged;
            CalendarData.SetOnlineData(merged, mergedNames);
            LastFetch = DateTime.Now;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CachePath));
                List<string> lines = new List<string>();
                foreach (KeyValuePair<DateTime, string> kv in merged)
                    lines.Add(kv.Key.ToString("yyyy-MM-dd") + "|" + kv.Value + "|" +
                        (mergedNames.ContainsKey(kv.Key) ? mergedNames[kv.Key] : ""));
                lines.Sort();
                File.WriteAllLines(CachePath, lines.ToArray());
            }
            catch { }
            Settings.HolidaysFetchedAt = LastFetch.Value.ToString("yyyy-MM-dd HH:mm") + "（" + merged.Count + " 条）";
            Settings.Save();
            return true;
        }

        private static string HttpGet(string url, int timeoutMs)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = "ChinaClock/1.0";
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream()))
                    return sr.ReadToEnd();
            }
            catch { return null; }
        }
    }

    // ============================ 日程备忘 ============================

    // 单条日程。三种来源（agenda.txt 每行一条）：
    //   2026-11-05|提交周报      一次性
    //   每年 05-20|结婚纪念日     公历每年重复
    //   农历 08-15|妈妈生日       农历每年重复
    // 内容开头可带 "HH:mm "（如 "15:00 例会"）→ 当天到点弹提醒（N1）
    internal sealed class AgendaItem
    {
        public DateTime Date;                       // 一次性日程的日期；重复日程=发生日（运行时填充）
        public int LunarMonth = -1, LunarDay = -1;  // 农历每年重复（正月=1，闰月不匹配）
        public int SolarMonth = -1, SolarDay = -1;  // 公历每年重复
        public string Text;
        public string Time;                         // 行首 HH:mm 或 null
        public bool Countdown;                      // 倒数日条目（"倒数 yyyy-MM-dd|名称"）：不入日程圆点，卡片/清单显示倒计时
        public int AdvanceDays;                     // 提前 N 天提醒（"提前 N 日期|内容"；0=不提前；带此前缀的条目经文件编辑）
        public DateTime EndDate;                    // 跨天日程的结束日（"开始 结束|内容"）；=MinValue 表示单日
        public int Seq;                             // 排序辅助（同日多条保持文件顺序）
        public string SourceLine;                   // 加载时的 agenda.txt 原始行（Trim 后）= 行级编辑身份；null=内存新建

        public bool Yearly { get { return LunarMonth > 0 || SolarMonth > 0; } }

        // 跨天日程（EndDate > Date）。编辑器不预填/不覆盖跨天条目（避免"编辑区间中某天
        // → 整段被复制成单日条目"），修改请直接编辑 agenda.txt
        public bool IsMultiDay { get { return EndDate > Date; } }

        public AgendaItem Copy(DateTime occur)
        {
            AgendaItem c = new AgendaItem();
            c.Date = occur;
            c.LunarMonth = LunarMonth; c.LunarDay = LunarDay;
            c.SolarMonth = SolarMonth; c.SolarDay = SolarDay;
            c.Text = Text; c.Time = Time;
            c.Countdown = Countdown;
            c.AdvanceDays = AdvanceDays; // 审查 T06：不复制会把"提前 3 天"的发生记录变成 0，提醒文本与去重键随之错误
            c.EndDate = EndDate;
            return c;
        }
    }

    internal static class AgendaStore
    {
        private static List<AgendaItem> _items;
        private static readonly Regex TimeRx = new Regex("^(\\d{1,2}:\\d{2})\\s*", RegexOptions.Compiled);
        // 提前 N 天前缀：中文 提前 / 英文 advance（大小写不敏感；英文别名供 AI/跨平台脚本生成，见 MCP bridge）
        private static readonly Regex AdvanceRx = new Regex("^(?:提前|advance)\\s*(\\d{1,2})\\s*",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // 剥离类型前缀并吞掉紧随的空白；忽略大小写（中文不受影响）。英文别名同义：
        // 倒数=countdown 农历=lunar 每年/公历=yearly/solar
        private static bool CutPrefix(ref string s, string p)
        {
            if (!s.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return false;
            s = s.Substring(p.Length).TrimStart();
            return true;
        }

        // 数据目录：CHINA_CLOCK_DATA_DIR 环境变量 > %APPDATA%\ChinaClock。
        // 环境变量供测试/便携场景把数据整体指到独立目录（审查 T15：交互测试脚本
        // 此前直写真实 %APPDATA% 数据，现统一走该入口 + 独立目录）
        public static readonly string DataDir = ResolveDataDir();
        public static readonly string FilePath = Path.Combine(DataDir, "agenda.txt");

        private static string ResolveDataDir()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable("CHINA_CLOCK_DATA_DIR");
                if (!string.IsNullOrEmpty(env))
                {
                    // 规范化成绝对路径（审查 S07）：相对路径会随工作目录变化，
                    // 导致实例身份、MCP 导出与实际数据位置对不上
                    string s = env.Trim();
                    try { s = Path.GetFullPath(s); } catch { }
                    s = s.TrimEnd('\\', '/');
                    return s.Length > 0 ? s : env;
                }
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ChinaClock");
        }

        public static void EnsureFile()
        {
            try
            {
                if (File.Exists(FilePath)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllLines(FilePath, new[]
                {
                    "# 日程备忘（每行一条）：",
                    "#   2026-11-05|提交周报        一次性日程",
                    "#   每年 05-20|结婚纪念日      公历每年重复",
                    "#   农历 08-15|妈妈生日        农历每年重复",
                    "#   倒数 2027-06-07|高考       倒数日（卡片/清单显示倒计时，当天弹提醒）",
                    "#   2026-01-01 2026-01-05|出差 跨天日程（区间内每天显示，可带时间提醒）",
                    "#   提前 3 2027-06-07|高考     提前 3 天弹提醒（也可加在 倒数/每年 前面）",
                    "# 内容开头可带时间：2026-11-05|15:00 例会 → 当天 15:00 弹提醒",
                });
            }
            catch { }
        }

        // 解析单行；格式不符返回 null（纯函数，自测覆盖）
        internal static AgendaItem ParseLine(string line)
        {
            if (line == null) return null;
            string t = line.Trim();
            int i = t.IndexOf('|');
            if (i <= 0) return null;
            string left = t.Substring(0, i).Trim();
            string text = t.Substring(i + 1).Trim();
            if (text.Length == 0) return null;

            AgendaItem it = new AgendaItem();
            // 提前 N 天提醒前缀（A7）：提前 3 2027-06-07|高考 / 提前 3 倒数 2027-06-07|高考；
            // 带此前缀的条目不从编辑器覆盖（防复制），改动请直接编辑 agenda.txt
            Match adv = AdvanceRx.Match(left);
            if (adv.Success) { it.AdvanceDays = int.Parse(adv.Groups[1].Value, CultureInfo.InvariantCulture); left = left.Substring(adv.Length).Trim(); }
            if (CutPrefix(ref left, "倒数") || CutPrefix(ref left, "countdown"))
            {
                // 倒数日：倒数 2027-06-07|高考 → 目标日提醒 + 卡片/清单显示倒计时
                DateTime cd;
                if (!DateTime.TryParseExact(left, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out cd)) return null;
                it.Countdown = true;
                it.Date = cd.Date;
            }
            else if (CutPrefix(ref left, "农历") || CutPrefix(ref left, "lunar"))
            {
                int dash = left.IndexOf('-');
                int m, d;
                if (dash <= 0 || !int.TryParse(left.Substring(0, dash), out m) || !int.TryParse(left.Substring(dash + 1), out d)) return null;
                if (m < 1 || m > 12 || d < 1 || d > 30) return null;
                it.LunarMonth = m; it.LunarDay = d;
            }
            else if (CutPrefix(ref left, "每年") || CutPrefix(ref left, "公历") || CutPrefix(ref left, "yearly") || CutPrefix(ref left, "solar"))
            {
                int dash = left.IndexOf('-');
                int m, d;
                if (dash <= 0 || !int.TryParse(left.Substring(0, dash), out m) || !int.TryParse(left.Substring(dash + 1), out d)) return null;
                // 审查 T10：完整校验月日组合——02-31/04-31 这类不存在的组合直接拒绝，
                // 否则带提前量时 new DateTime 抛异常会中断整轮提醒扫描。
                // 02-29 按约定接受（闰年生效，OccursOn 天然只在闰年命中）
                if (m < 1 || m > 12 || d < 1 || d > DateTime.DaysInMonth(2000, m)) return null; // 2000 闰年：2 月上限 29
                it.SolarMonth = m; it.SolarDay = d;
            }
            else
            {
                // 一次性：单日期，或 "开始 结束"（跨天区间，如 2026-01-01 2026-01-05）
                int sp = left.IndexOf(' ');
                string s1 = sp > 0 ? left.Substring(0, sp).Trim() : left;
                DateTime d0;
                if (!DateTime.TryParseExact(s1, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d0)) return null;
                it.Date = d0.Date;
                if (sp > 0)
                {
                    DateTime d2;
                    if (!DateTime.TryParseExact(left.Substring(sp + 1).Trim(), "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out d2) || d2 < d0) return null;
                    it.EndDate = d2.Date;
                }
            }

            Match tm = TimeRx.Match(text);
            if (tm.Success)
            {
                it.Time = tm.Groups[1].Value;
                text = text.Substring(tm.Length).Trim();
                if (text.Length == 0) return null;
            }
            it.Text = text;
            return it;
        }

        // 读取失败标记（审查 T02）：文件被占用/IO 错误 ≠ 没有日程。置位后所有查询
        // 返回空、所有写路径拒绝执行，避免把读失败当成"本地全删"去覆盖或同步
        private static string _loadError;

        // 无法解析的行（审查 S04）：远端手机端半输入/非法日期的内容，同步时原样保留
        // 在文件里供用户查看与手工修复，但既不参与合并、也不参与删除推导
        private static List<string> _extraLines = new List<string>();

        // 最近一次读取失败原因；null=读取正常。供管理器/同步展示可读错误
        public static string LoadError { get { return _loadError; } }

        private static void EnsureLoaded()
        {
            if (_items != null) return;
            _items = new List<AgendaItem>();
            try
            {
                EnsureFile();
                int seq = 0;
                _extraLines = new List<string>();
                foreach (string raw in File.ReadAllLines(FilePath))
                {
                    AgendaItem it = ParseLine(raw);
                    if (it != null) { it.Seq = seq++; it.SourceLine = raw.Trim(); _items.Add(it); }
                    else
                    {
                        string t = raw.Trim();
                        if (t.Length > 0 && !t.StartsWith("#")) _extraLines.Add(t); // 审查 S04：待修复行
                    }
                }
                _loadError = null;
            }
            catch (Exception ex) { _items = null; _loadError = ex.Message; } // 保持未加载态，写路径据此拒绝
        }

        public static void Reload() { _items = null; }

        // 读取失败时 _items 保持 null（审查 R02）：所有查询经此统一取条目，
        // 失败返回空集而不是抛 NullReference/ArgumentNull 异常
        private static List<AgendaItem> ItemsOrNull()
        {
            EnsureLoaded();
            return _items;
        }

        // 外部变更检测（MCP bridge / 手编辑器直改 agenda.txt）：提醒扫描（15s）前比对
        // LastWriteTime，变了才重读——文件为中心的接入协议（见 README「MCP 接入」）不需要
        // 常驻 IPC；内部写入也会触发一次无害的即时重读
        private static DateTime _lastSeenWrite = DateTime.MinValue;
        public static void CheckExternalChange()
        {
            try
            {
                DateTime w = File.GetLastWriteTimeUtc(FilePath);
                if (w == _lastSeenWrite) return;
                _lastSeenWrite = w;
                Reload();
            }
            catch { }
        }

        // 某条日程是否发生在 d（农历条目不匹配闰月；倒数日不是日程，走 On/Upcoming 单独路径）。
        // 底层农历支持范围外的日期（审查 R07）：农历每年条目视为不发生，不抛越界异常
        private static bool OccursOn(AgendaItem it, DateTime d)
        {
            if (it.Countdown) return false;
            if (it.Yearly)
            {
                if (it.SolarMonth > 0) return d.Month == it.SolarMonth && d.Day == it.SolarDay;
                if (!CalendarData.InLunarRange(d)) return false;
                int ly, lm, ld; bool leap;
                CalendarData.LunarOf(d, out ly, out lm, out leap, out ld);
                return !leap && lm == it.LunarMonth && ld == it.LunarDay;
            }
            DateTime end = it.EndDate > it.Date ? it.EndDate : it.Date; // 跨天区间逐日发生
            return d >= it.Date && d <= end;
        }

        public static bool Has(DateTime d)
        {
            List<AgendaItem> items = ItemsOrNull();
            if (items == null) return false; // 读取失败（审查 R02）：不抛异常，按"无法确认"返回否
            foreach (AgendaItem it in items) if (OccursOn(it, d)) return true;
            return false;
        }

        // 行正文（时间前缀与解析对称）：编辑器预填 → 保存 往返不丢 HH:mm（此前
        // 解析时剥离 Time、保存只写 Text，编辑过一次带时间日程即永久丢提醒）
        private static string LineText(AgendaItem it)
        {
            return it.Time != null ? it.Time + " " + it.Text : it.Text;
        }

        // 某天全部日程文本（含农历/公历重复/跨天条目，带时间前缀），供悬停提示
        public static List<string> For(DateTime d)
        {
            List<AgendaItem> items = ItemsOrNull();
            List<string> list = new List<string>();
            if (items == null) return list; // 读取失败（审查 R02）：空集不抛
            foreach (AgendaItem it in items)
                if (OccursOn(it, d) && !it.Countdown) list.Add(LineText(it));
            return list;
        }

        // 编辑器预填版：跨天/倒数/提前提醒/每年重复条目不进编辑器（审查 T07：重复项
        // 预填后保存会被复制成单日条目，且删除/改名都作用不到原规则）。重复项改由
        // ForRecurring 以只读提示展示，编辑入口收敛到日程管理
        public static List<string> ForEditable(DateTime d)
        {
            List<AgendaItem> items = ItemsOrNull();
            List<string> list = new List<string>();
            if (items == null) return list;
            foreach (AgendaItem it in items)
                if (OccursOn(it, d) && !it.Yearly && !it.IsMultiDay && !it.Countdown && it.AdvanceDays == 0) list.Add(LineText(it));
            return list;
        }

        // 某天的重复类条目预览（每年/农历），供编辑器只读提示（不进可编辑文本框）
        public static List<string> ForRecurring(DateTime d)
        {
            List<AgendaItem> items = ItemsOrNull();
            List<string> list = new List<string>();
            if (items == null) return list;
            foreach (AgendaItem it in items)
                if (it.Yearly && OccursOn(it, d)) list.Add((it.LunarMonth > 0 ? "农历 " : "每年 ") + (it.LunarMonth > 0
                    ? it.LunarMonth.ToString("00-", CultureInfo.InvariantCulture) + it.LunarDay.ToString("00", CultureInfo.InvariantCulture)
                    : it.SolarMonth.ToString("00-", CultureInfo.InvariantCulture) + it.SolarDay.ToString("00", CultureInfo.InvariantCulture))
                    + "|" + LineText(it));
            return list;
        }

        // 某天全部条目（含重复；倒数日在目标当天也产生一条提醒），供提醒
        public static List<AgendaItem> On(DateTime d)
        {
            List<AgendaItem> items = ItemsOrNull();
            List<AgendaItem> list = new List<AgendaItem>();
            if (items == null) return list;
            foreach (AgendaItem it in items)
                if (it.Countdown ? it.Date == d.Date : OccursOn(it, d)) list.Add(it.Copy(d));
            return list;
        }

        // 最近一个未到的倒数日（供详情卡片胶囊）：无则返回 null
        public static AgendaItem NextCountdown(DateTime from)
        {
            List<AgendaItem> items = ItemsOrNull();
            if (items == null) return null;
            AgendaItem best = null;
            foreach (AgendaItem it in items)
                if (it.Countdown && it.Date >= from.Date && (best == null || it.Date < best.Date))
                    best = it;
            return best;
        }

        // 今天应触发"提前 N 天"提醒的条目（A7）。一次性/倒数按 Date，每年公历按下一次
        // MM-DD（02-29 用 TryNextSolarOccurrence 找下一个合法年）、农历每年先换算实际
        // 发生日再减提前量（审查 T06：此前农历直接跳过）。N=0 不参与；单条换算失败只跳过
        // 该条，不影响其余提醒
        public static List<AgendaItem> AdvanceDue(DateTime today)
        {
            EnsureLoaded();
            List<AgendaItem> list = new List<AgendaItem>();
            if (_items == null) return list; // 读取失败：不扫描也不抛
            foreach (AgendaItem it in _items)
            {
                if (it.AdvanceDays <= 0) continue;
                try
                {
                    DateTime occur;
                    if (it.SolarMonth > 0)
                    {
                        if (!TryNextSolarOccurrence(today, it.SolarMonth, it.SolarDay, out occur)) continue;
                    }
                    else if (it.LunarMonth > 0)
                    {
                        if (!TryNextLunarOccurrence(today, it.LunarMonth, it.LunarDay, out occur)) continue;
                    }
                    else occur = it.Date;
                    if (today == occur.AddDays(-it.AdvanceDays)) list.Add(it.Copy(occur));
                }
                catch { } // 单条坏数据不中断整批（审查 T10）
            }
            return list;
        }

        // 下一个未到的公历每年发生日（>= today）。02-29 在非闰年顺延到下一个闰年（最多 +8 年）
        internal static bool TryNextSolarOccurrence(DateTime today, int month, int day, out DateTime occur)
        {
            for (int y = today.Year; y <= today.Year + 8; y++)
            {
                if (day > DateTime.DaysInMonth(y, month)) continue;
                DateTime d = new DateTime(y, month, day);
                if (d >= today.Date) { occur = d; return true; }
            }
            occur = DateTime.MinValue;
            return false;
        }

        // 下一个未到的农历每年发生日（>= today）。
        // 审查 R04 两处修正：
        // 1. 从"今天所属的农历年"起扫（春节前 today 的农历年仍是上一年）——
        //    2027-01-19 查 腊月十五 应得 2027-01-22（农历丙午年腊月），此前按公历
        //    2027 年当农历年起点，直接漏掉春节前的所有提前提醒；
        // 2. 缓存键包含查询日——此前按公历年缓存，跨天后命中过期值只返回 false
        //    不重算，长期运行会漏掉下一年的提醒。当年该农历日不存在（如无三十）
        //    顺延下一个农历年
        internal static bool TryNextLunarOccurrence(DateTime today, int lunarMonth, int lunarDay, out DateTime occur)
        {
            long key = ((long)(today.Date - new DateTime(2000, 1, 1)).Days) * 10000L + lunarMonth * 100 + lunarDay;
            if (_lunarOccurCache.Count > 1000) _lunarOccurCache.Clear(); // 每日每条目一键，防无限增长
            DateTime hit;
            if (_lunarOccurCache.TryGetValue(key, out hit))
            {
                if (hit == DateTime.MinValue) { occur = DateTime.MinValue; return false; }
                occur = hit;
                return hit >= today.Date;
            }
            int lyNow, lmDummy, ldDummy; bool leapDummy;
            CalendarData.LunarOf(today, out lyNow, out lmDummy, out leapDummy, out ldDummy); // 今天所属农历年
            for (int y = lyNow; y <= lyNow + 3; y++)
            {
                bool ok;
                try { hit = CalendarData.LunarDate(y, lunarMonth, lunarDay); ok = true; }
                catch { ok = false; } // 该农历年此日不存在（廿九/三十差异）
                if (ok && hit >= today.Date) { _lunarOccurCache[key] = hit; occur = hit; return true; }
            }
            _lunarOccurCache[key] = DateTime.MinValue;
            occur = DateTime.MinValue;
            return false;
        }

        private static readonly Dictionary<long, DateTime> _lunarOccurCache = new Dictionary<long, DateTime>();

        // [from, from+days) 内的发生记录，按日期+文件顺序排序（近期日程列表 N2）。
        // 倒数日也进清单，文本后缀倒计时天数（from 之后）
        public static List<AgendaItem> Upcoming(DateTime from, int days)
        {
            List<AgendaItem> items = ItemsOrNull();
            List<AgendaItem> list = new List<AgendaItem>();
            if (items == null) return list; // 读取失败（审查 R02）
            int seq = 0;
            for (DateTime d = from.Date; d < from.Date.AddDays(days); d = d.AddDays(1))
                foreach (AgendaItem it in items)
                {
                    bool hit = it.Countdown ? it.Date == d.Date : OccursOn(it, d);
                    if (!hit) continue;
                    AgendaItem c = it.Copy(d);
                    if (it.Countdown)
                    {
                        int n = (int)(d - from.Date).TotalDays;
                        c.Text += n == 0 ? "（今天）" : "（还有 " + n + " 天）";
                    }
                    c.Seq = seq++;
                    list.Add(c);
                }
            list.Sort(delegate(AgendaItem a, AgendaItem b)
            {
                int c = a.Date.CompareTo(b.Date);
                return c != 0 ? c : a.Seq.CompareTo(b.Seq);
            });
            return list;
        }

        // 覆盖 d 当天的一次性日程（空列表=清除）；农历/每年重复/倒数日/跨天/提前提醒条目不受影响。
        // 全程持锁 + 行级合并（审查 R01/S01）：
        //   baseline = 打开编辑窗口时用户"看到过"的当天行（规范行集合）。
        //   保存时只删除"基线里有、用户改完里没有"的行——用户没见过的行（外部同期新增）
        //   一律保留，不再按"整天替换"把别人刚加的日程删掉。
        //   baseline=null 时退化为旧语义（整天替换，仅供无基线调用方）。
        // 返回 false=读锁失败/读取失败/写盘失败
        public static bool Set(DateTime d, List<string> texts, HashSet<string> baseline)
        {
            bool acquired;
            using (IDisposable lk = TryAcquireFileLock(out acquired))
            {
                if (!acquired) { _loadError = "agenda.txt 被其他写入方占用，未能获取写锁"; return false; }
                List<string> raw;
                try { raw = new List<string>(File.ReadAllLines(FilePath)); }
                catch (Exception ex) { _loadError = ex.Message; return false; }
                if (!File.Exists(FilePath) && raw.Count == 0) raw = HeaderLines();

                // 用户改完的目标集合（规范行）
                List<string> target = new List<string>();
                if (texts != null)
                    foreach (string t in texts)
                    {
                        // 与解析对称：行首 HH:mm 提取为 Time（否则保存后丢时间、提醒失效）
                        AgendaItem it = new AgendaItem(); it.Date = d.Date;
                        string s = t;
                        Match tm = TimeRx.Match(s);
                        if (tm.Success) { it.Time = tm.Groups[1].Value; s = s.Substring(tm.Length).Trim(); }
                        if (s.Length == 0) continue;
                        it.Text = s;
                        target.Add(BuildLine(it));
                    }
                var targetSet = new HashSet<string>(target);

                var next = new List<string>(raw);
                for (int i = next.Count - 1; i >= 0; i--)
                {
                    string t = next[i].Trim();
                    if (t.Length == 0 || t.StartsWith("#")) continue;
                    AgendaItem it = ParseLine(t);
                    if (it == null) continue;
                    if (!it.Yearly && !it.Countdown && it.AdvanceDays == 0
                        && !(it.EndDate > it.Date) && it.Date != d.Date) continue;
                    if (!it.Yearly && !it.Countdown && it.AdvanceDays == 0
                        && !(it.EndDate > it.Date) && it.Date == d.Date)
                    {
                        string canon = CanonicalLine(t);
                        if (baseline != null)
                        {
                            // 基线模式：只删"用户见过且现在不要了"的行；外部新增保留
                            if (baseline.Contains(canon) && !targetSet.Contains(canon)) next.RemoveAt(i);
                            else if (!baseline.Contains(canon) && !targetSet.Contains(canon))
                            {
                                // 用户没见过的新增行：保留原样，不动
                            }
                        }
                        else
                        {
                            // 无基线：整天替换（旧语义）
                            if (!targetSet.Contains(canon)) next.RemoveAt(i);
                        }
                    }
                }
                // 目标集合里还没在文件中的行（用户新增/改名后的新内容）→ 追加
                var present = new HashSet<string>();
                foreach (string l in next)
                {
                    string t = l.Trim();
                    if (t.Length == 0 || t.StartsWith("#")) continue;
                    AgendaItem it = ParseLine(t);
                    if (it == null) continue;
                    if (!it.Yearly && !it.Countdown && it.AdvanceDays == 0
                        && !(it.EndDate > it.Date) && it.Date == d.Date) present.Add(CanonicalLine(t));
                }
                foreach (string c in target)
                    if (!present.Contains(c)) { next.Add(c); present.Add(c); }

                if (!WriteLinesAtomic(next)) return false;
                Reload(); // 下次访问按新文件重载
                return true;
            }
        }

        // 打开编辑器时的基线：当天可编辑的一次性条目（规范行集合）
        public static HashSet<string> EditableBaseline(DateTime d)
        {
            var set = new HashSet<string>();
            List<AgendaItem> items = ItemsOrNull();
            if (items == null) return set;
            foreach (AgendaItem it in items)
                if (OccursOn(it, d) && !it.Yearly && !it.IsMultiDay && !it.Countdown && it.AdvanceDays == 0)
                    set.Add(BuildLine(it));
            return set;
        }

        // 全量替换有效日程（飞书同步引擎用，可能在后台线程调用）：
        // 先本地构建完整列表再一次性换引用，避免与 UI 线程枚举 _items 竞态。
        // 返回 false=读取失败（拒绝全量覆盖）或写盘失败（保留原文件）
        public static bool ReplaceAll(List<string> lines)
        {
            EnsureLoaded();
            if (_items == null) return false; // 读取失败（审查 T02）：不能拿空列表当新全集落盘
            var built = new List<AgendaItem>();
            var extra = new List<string>(); // 无法解析的行（审查 S04）：保留为待修复条目，不静默丢弃
            int seq = 0;
            foreach (string t in lines)
            {
                AgendaItem it = ParseLine(t);
                if (it != null) { it.Seq = seq++; it.SourceLine = t; built.Add(it); }
                else if (t != null && t.Trim().Length > 0 && !t.Trim().StartsWith("#")) extra.Add(t.Trim());
            }
            _items = built;
            _extraLines = extra;
            return WriteFile();
        }

        // 目录规范化：绝对路径 + 去掉尾部分隔符（Windows 上 "C:\A" 与 "C:\A\" 视为同一目录）
        internal static string NormalizeDir(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return dir;
            string s = dir.Trim();
            try { s = Path.GetFullPath(s); } catch { }
            s = s.TrimEnd('\\', '/');
            return s.Length == 0 ? dir : s;
        }

        // 当前有效日程行（Trim 后、非注释、可解析、去重）——同步身份与上传来源。
        // 返回 false=读取失败（审查 T02：调用方必须终止本轮同步，不得当作"本地为空"）
        public static bool TryValidLines(out List<string> lines)
        {
            try
            {
                lines = FilterLines(File.ReadAllLines(FilePath));
                return true;
            }
            catch (Exception ex)
            {
                lines = null;
                _loadError = ex.Message;
                return false;
            }
        }

        // 纯函数（--selftest 覆盖）：原始行 → 有效日程行（保序、去重、剔注释与非法行）
        internal static List<string> FilterLines(string[] raw)
        {
            var list = new List<string>();
            var seen = new HashSet<string>();
            if (raw != null)
                foreach (string r in raw)
                {
                    string t = r.Trim();
                    if (t.Length == 0 || t.StartsWith("#")) continue;
                    if (ParseLine(t) == null) continue;
                    if (seen.Add(t)) list.Add(t);
                }
            return list;
        }

        // 行的规范化身份（审查 R03 路径A）：yearly 5-20|x 与 每年 05-20|x 是同一条日程，
        // 本地落盘会规范化而远端保留原文——同步/快照统一按规范形比较，否则远端删除
        // 会在下轮被当作"本地新增"重新上传（删除复活）。无法解析的行保持原文
        internal static string CanonicalLine(string line)
        {
            string t = (line ?? "").Trim();
            if (t.Length == 0 || t.StartsWith("#")) return t;
            AgendaItem it = ParseLine(t);
            return it != null ? BuildLine(it) : t;
        }

        // 批量规范化 + 去重（保序）
        internal static List<string> CanonicalLines(List<string> lines)
        {
            var list = new List<string>();
            var seen = new HashSet<string>();
            if (lines != null)
                foreach (string s in lines)
                    if (seen.Add(CanonicalLine(s))) list.Add(CanonicalLine(s));
            return list;
        }

        // 供日程管理弹窗：全量条目副本（文件顺序）。读取失败（审查 R02）返回空集，
        // 由管理器用 LoadError 横幅提示，不再抛 ArgumentNullException
        internal static List<AgendaItem> AllItems()
        {
            List<AgendaItem> items = ItemsOrNull();
            return items != null ? new List<AgendaItem>(items) : new List<AgendaItem>();
        }

        // 供日程管理弹窗：行级合并保存（审查 T01/T14/R01）。不重建整文件——从磁盘最新
        // 内容出发，只替换/移除/追加被明确编辑的行，外部新增与注释/坏行原样保留。
        // edits：每项 = (原始行文本 null=本次新增, 当前条目 null=删除该原始行)
        // 返回错误文本（null=成功）。
        // 冲突确认在取锁之前完成（审查 R01：持锁弹窗等用户点击，会饿死其他写入口的
        // 2s 超时）；取锁后重读最新内容再合并——等待期间文件再变也按最新状态处理
        internal static string SaveManagerEdits(List<ManagerEdit> edits)
        {
            List<string> peek;
            try { peek = new List<string>(File.ReadAllLines(FilePath)); }
            catch (Exception ex) { return "读取日程文件失败，未保存：" + ex.Message; }
            List<string> earlyConflicts;
            MergeManagerEdits(peek, edits, out earlyConflicts);
            if (earlyConflicts.Count > 0 && (_confirmManagerConflict == null || !_confirmManagerConflict(earlyConflicts)))
                return "已取消保存。";

            bool acquired;
            using (IDisposable lk = TryAcquireFileLock(out acquired))
            {
                if (!acquired) return "agenda.txt 被其他写入方占用，未能获取写锁，未保存。";
                List<string> raw;
                try { raw = new List<string>(File.ReadAllLines(FilePath)); }
                catch (Exception ex) { return "读取日程文件失败，未保存：" + ex.Message; }

                // 用户已确认过冲突（或无冲突）：二次合并遇到新冲突按追加处理，不再弹窗
                List<string> conflicts;
                List<string> next = MergeManagerEdits(raw, edits, out conflicts);
                if (!WriteLinesAtomic(next)) return "写盘失败，原文件未改动。";
                Reload(); // 下次访问按新文件重载
                return null;
            }
        }

        // 供 UI 注入的冲突确认回调（避免存储层依赖 WinForms）：返回 true=继续（冲突行按新增追加）
        internal static Func<List<string>, bool> _confirmManagerConflict;

        // 管理器保存的行级变更
        internal sealed class ManagerEdit
        {
            public string OrigLine;  // agenda.txt 原始行（Trim 后）；null=本次新增
            public AgendaItem Item;  // 编辑后的条目；null=删除 OrigLine
        }

        // 纯函数（--selftest 覆盖）：把管理器行级变更合并进最新文件内容。
        // - 只动与 OrigLine 精确匹配的行（第一个命中），注释/坏行/外部新增不受影响
        // - 原始行已不存在 → 记入 conflicts（删除=无事可做跳过；编辑/新增按追加处理）
        // - 新增条目追加到文件末尾
        internal static List<string> MergeManagerEdits(List<string> raw, List<ManagerEdit> edits, out List<string> conflicts)
        {
            conflicts = new List<string>();
            List<string> next = new List<string>(raw != null ? raw : new List<string>());
            List<string> appends = new List<string>();
            if (edits != null)
                foreach (ManagerEdit ed in edits)
                {
                    if (ed == null || (ed.OrigLine == null && ed.Item == null)) continue;
                    int idx = -1;
                    if (ed.OrigLine != null)
                        for (int i = 0; i < next.Count; i++)
                            if (next[i].Trim() == ed.OrigLine) { idx = i; break; }

                    if (idx < 0)
                    {
                        // 原始行不在最新文件里：外部已删=目标消失；外部已改=不能盲改
                        if (ed.OrigLine != null && ed.Item == null) continue;             // 删除：外部已删，无事可做
                        if (ed.OrigLine != null) conflicts.Add(ed.OrigLine);              // 编辑：原始行被外部改动
                        if (ed.Item != null) appends.Add(BuildLine(ed.Item));             // 编辑冲突确认后/新增：追加
                        continue;
                    }
                    if (ed.Item == null) next.RemoveAt(idx);                              // 删除命中行
                    else next[idx] = BuildLine(ed.Item);                                  // 原地替换
                }
            next.AddRange(appends);
            return next;
        }

        // 跨进程文件锁（审查 T01/R01）：主程序与 MCP bridge 的读-改-写序列共用同一把
        // 命名互斥体，串行化对 agenda.txt 的写事务。strict：获取失败（超时/异常）返回
        // acquired=false，调用方必须中止——绝不 fail-open 无锁写盘
        internal static IDisposable TryAcquireFileLock(out bool acquired)
        {
            AgendaFileLock lk = new AgendaFileLock();
            acquired = lk.Held;
            if (!acquired) { lk.Dispose(); return null; }
            return lk;
        }

        private sealed class AgendaFileLock : IDisposable
        {
            private System.Threading.Mutex _m;
            private bool _held;
            public bool Held { get { return _held; } }
            public AgendaFileLock()
            {
                try
                {
                    _m = new System.Threading.Mutex(false, "Local\\ChinaClock_AgendaFile");
                    _held = _m.WaitOne(2000);
                }
                catch (System.Threading.AbandonedMutexException)
                {
                    // 前一个持有者异常退出（审查 S05）：WaitOne 抛异常但**锁已授予本线程**，
                    // 必须按"已持有"处理并在 Dispose 里释放，否则锁泄漏、后续写入全被堵死
                    _held = true;
                    _loadError = "上次写入方异常退出，已接管写锁（文件可能不完整，请核对 agenda.txt）";
                }
                catch { _m = null; _held = false; }
            }
            public void Dispose()
            {
                try { if (_m != null && _held) _m.ReleaseMutex(); } catch { }
                try { if (_m != null) _m.Dispose(); } catch { }
                _m = null; _held = false;
            }
        }

        // 单条日程 → 规范行（WriteFile 与日程管理弹窗的保存预览共用）
        // 日期一律 InvariantCulture（审查 T13：默认文化如 th-TH 会把 2027 写成佛历 2570）
        internal static string BuildLine(AgendaItem it)
        {
            string datePart;
            if (it.Countdown) datePart = "倒数 " + ItDate(it.Date);
            else if (it.Yearly)
                datePart = (it.LunarMonth > 0 ? "农历 " : "每年 ")
                    + (it.LunarMonth > 0 ? it.LunarMonth.ToString("00-", CultureInfo.InvariantCulture) + it.LunarDay.ToString("00", CultureInfo.InvariantCulture)
                                         : it.SolarMonth.ToString("00-", CultureInfo.InvariantCulture) + it.SolarDay.ToString("00", CultureInfo.InvariantCulture));
            else
                datePart = it.EndDate > it.Date
                    ? ItDate(it.Date) + " " + ItDate(it.EndDate)
                    : ItDate(it.Date);
            if (it.AdvanceDays > 0) datePart = "提前 " + it.AdvanceDays + " " + datePart;
            return datePart + "|" + LineText(it);
        }

        // yyyy-MM-dd（InvariantCulture，机器可读格式统一入口）
        internal static string ItDate(DateTime d)
        {
            return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        // 文件表头注释（EnsureFile / WriteFile / Set 新建共用）
        internal static List<string> HeaderLines()
        {
            return new List<string>
            {
                "# 日程备忘（每行一条）：",
                "#   2026-11-05|提交周报        一次性日程",
                "#   每年 05-20|结婚纪念日      公历每年重复",
                "#   农历 08-15|妈妈生日        农历每年重复",
                "#   倒数 2027-06-07|高考       倒数日（卡片/清单显示倒计时，当天弹提醒）",
                "#   2026-01-01 2026-01-05|出差 跨天日程（区间内每天显示，可带时间提醒）",
                "#   提前 3 2027-06-07|高考     提前 3 天弹提醒（也可加在 倒数/每年 前面）",
                "# 内容开头可带时间：2026-11-05|15:00 例会 → 当天 15:00 弹提醒",
            };
        }

        // canonical 全量写盘：倒数 → 每年（农历在前） → 一次性（按日期）；表头注释重生成。
        // 原子替换 + .bak 可恢复备份（审查 T01/T02）：先写同目录唯一临时文件，成功后
        // File.Replace（保留 .bak）；Replace 不可用时回退 备份拷贝+覆盖。返回 false=未落盘。
        // 仅同步 ReplaceAll 走本方法（行级保存走 SaveManagerEdits/Set 的事务）
        private static bool WriteFile()
        {
            List<string> lines = HeaderLines();
            foreach (AgendaItem it in _items) if (it.Countdown) lines.Add(BuildLine(it));
            foreach (AgendaItem it in _items) if (it.Yearly) lines.Add(BuildLine(it));
            List<AgendaItem> once = new List<AgendaItem>();
            foreach (AgendaItem it in _items) if (!it.Yearly && !it.Countdown) once.Add(it);
            once.Sort(delegate(AgendaItem a, AgendaItem b) { return a.Date.CompareTo(b.Date); });
            // 跨天条目写成 "开始 结束|内容"、提前条目带 "提前 N " 前缀（BuildLine 与日程管理弹窗的保存预览共用）
            foreach (AgendaItem it in once) lines.Add(BuildLine(it));
            // 待修复行（审查 S04）：无法解析的内容原样保留在文件末尾，用户可见可改
            foreach (string x in _extraLines) lines.Add(x);

            bool acquired;
            using (IDisposable lk = TryAcquireFileLock(out acquired))
            {
                if (!acquired) return false; // 拿不到锁按失败处理，保留原文件
                return WriteLinesAtomic(lines);
            }
        }

        // 原子写任意行集合（WriteFile 与管理器合并保存共用）：临时文件 + File.Replace +
        // .bak 备份；Replace 不支持时回退备份拷贝+覆盖。失败时不触碰原文件
        internal static bool WriteLinesAtomic(List<string> lines)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                string tmp = FilePath + ".tmp-" + Guid.NewGuid().ToString("N");
                File.WriteAllLines(tmp, lines.ToArray(), new UTF8Encoding(false));
                string bak = FilePath + ".bak";
                try
                {
                    if (File.Exists(FilePath)) File.Replace(tmp, FilePath, bak);
                    else File.Move(tmp, FilePath);
                }
                catch (PlatformNotSupportedException) { FallBackCopy(tmp, bak); }
                catch (IOException) { FallBackCopy(tmp, bak); }
                try { _lastSeenWrite = File.GetLastWriteTimeUtc(FilePath); } catch { } // 自写后不必触发外部变更重读
                return true;
            }
            catch { return false; }
        }

        // File.Replace 不可用（POSIX/特殊文件系统）时的回退：旧内容先拷贝为 .bak 再覆盖
        private static void FallBackCopy(string tmp, string bak)
        {
            try { if (File.Exists(FilePath)) File.Copy(FilePath, bak, true); } catch { }
            File.Copy(tmp, FilePath, true);
            try { File.Delete(tmp); } catch { }
        }
    }

    // ============================ 历法数据 ============================

    // 农历（.NET 内置 ChineseLunisolarCalendar，1901-2100）+ 节气（寿星公式，21 世纪）
    // + 干支纪年/月/日 + 节日 + 法定假日 + holidays.txt 自定义 休/班
    internal static class CalendarData
    {
        private static readonly ChineseLunisolarCalendar Lunar = new ChineseLunisolarCalendar();
        // 干支三表供 Almanac（黄历）复用（F1）
        internal static readonly string[] Stems = { "甲", "乙", "丙", "丁", "戊", "己", "庚", "辛", "壬", "癸" };
        internal static readonly string[] Branches = { "子", "丑", "寅", "卯", "辰", "巳", "午", "未", "申", "酉", "戌", "亥" };
        internal static readonly string[] Animals = { "鼠", "牛", "虎", "兔", "龙", "蛇", "马", "羊", "猴", "鸡", "狗", "猪" };
        private static readonly string[] LunarMonths = { "正月", "二月", "三月", "四月", "五月", "六月", "七月", "八月", "九月", "十月", "冬月", "腊月" };
        private static readonly string[] LunarDays = {
            "初一","初二","初三","初四","初五","初六","初七","初八","初九","初十",
            "十一","十二","十三","十四","十五","十六","十七","十八","十九","二十",
            "廿一","廿二","廿三","廿四","廿五","廿六","廿七","廿八","廿九","三十" };

        // 节气：按 小寒(1月)→冬至(12月) 顺序；day = floor(y*0.2422 + C) - floor(y/4)，y=年份%100
        private static readonly string[] TermNames = {
            "小寒","大寒","立春","雨水","惊蛰","春分","清明","谷雨",
            "立夏","小满","芒种","夏至","小暑","大暑","立秋","处暑",
            "白露","秋分","寒露","霜降","立冬","小雪","大雪","冬至" };
        private static readonly double[] TermC = {
            5.4055,20.12,3.87,18.73,5.63,20.646,4.81,20.1,
            5.52,21.04,5.678,21.37,7.108,22.83,7.5,23.13,
            7.646,23.042,8.318,23.438,7.438,22.36,7.18,21.94 };
        private static readonly int[] TermMonth = { 1,1,2,2,3,3,4,4,5,5,6,6,7,7,8,8,9,9,10,10,11,11,12,12 };

        private static readonly Dictionary<string, DateTime> _termCache = new Dictionary<string, DateTime>();
        private static readonly Dictionary<int, DateTime> _cnyCache = new Dictionary<int, DateTime>();
        private static readonly Dictionary<int, DateTime[]> _termYearCache = new Dictionary<int, DateTime[]>();
        private static Dictionary<DateTime, string> _overrides;
        private static Dictionary<DateTime, string> _online; // holiday-cn 在线假日数据（B1）

        public sealed class DayInfo
        {
            public string LunarText;      // 农历日短格式（网格小字）：廿四 / 十月（初一显示月名）
            public string LunarFullText;  // 农历日完整格式（面板头部）：九月廿四
            public string TermName;       // 节气名或 null
            public string Festival;       // 节日名或 null
            public bool StatutoryRest;    // 法定假日
            public string Badge;          // "休"/"班"/null（含 holidays.txt 覆盖）
            public string GanZhiYear, GanZhiMonth, GanZhiDay, Animal;
        }

        // DayInfo 日期缓存：Get 每次含多次农历换算，月历每帧逐格调用（滚动动画 60fps）必须缓存；
        // 覆盖数据/在线假日变更时由 ReloadOverrides/SetOnlineData 清空
        private static Dictionary<DateTime, DayInfo> _diCache = new Dictionary<DateTime, DayInfo>();

        private static void ClearDiCache()
        {
            if (_diCache != null) _diCache.Clear();
        }

        public static DayInfo Get(DateTime d)
        {
            d = d.Date;
            DayInfo cached;
            if (_diCache.TryGetValue(d, out cached)) return cached;
            DayInfo di = new DayInfo();
            int ly, lm, ld; bool leap;
            // 越界防护（审查 T10）：网格灰显邻月日期可能落在底层农历支持范围之外
            //（如查看 1901-01 时的 1900-12 格、2100-12 后段），降级显示而不抛异常
            if (!InLunarRange(d))
            {
                di.TermName = null;
                di.Festival = SolarFestivalName(d);
                bool weekend10 = d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday;
                di.Badge = weekend10 ? "休" : null;
                di.LunarText = "";
                di.LunarFullText = "";
                _diCache[d] = di;
                return di;
            }
            ToLunar(d, out ly, out lm, out leap, out ld);
            // 仅初一（含闰月初一）展示月名，其余展示日名（审查 T08：此前闰月整月
            // 固定显示"闰X月"，看不到对应日名）
            di.LunarText = ld == 1 ? (leap ? "闰" : "") + LunarMonths[lm - 1] : LunarDays[ld - 1];
            di.LunarFullText = (leap ? "闰" : "") + LunarMonths[lm - 1] + LunarDays[ld - 1];
            di.TermName = TermOfDay(d);
            di.Festival = SolarFestivalName(d) ?? LunarFestivalName(d);
            di.StatutoryRest = IsStatutoryRest(d);

            int gz = Mod((int)(d - new DateTime(1949, 10, 1)).Days, 60); // 1949-10-01 = 甲子日
            di.GanZhiDay = Stems[gz % 10] + Branches[gz % 12];
            di.GanZhiYear = Stems[Mod(ly - 4, 10)] + Branches[Mod(ly - 4, 12)];
            di.Animal = Animals[Mod(ly - 4, 12)];
            di.GanZhiMonth = GanZhiMonthName(d);

            string ov = OverrideFor(d);
            // 角标优先级：holidays.txt 手动配置 > 在线假日数据(B1) > 法定假日 > 普通周末（周末也是休息日）
            bool weekend = d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday;
            di.Badge = ov ?? (di.StatutoryRest || weekend ? "休" : null);
            _diCache[d] = di;
            return di;
        }

        // ---- 农历 ----

        // .NET 农历月份是含闰月的序号（闰 m 月自身占 lm 序号位）：闰月当天 month==lm，
        // 也要归一到真实月号 m（审查 T08：此前只在 month>lm 时减一，闰六月被显示成"闰七月"）
        private static void ToLunar(DateTime d, out int year, out int month, out bool leap, out int day)
        {
            year = Lunar.GetYear(d);
            month = Lunar.GetMonth(d);
            day = Lunar.GetDayOfMonth(d);
            int lm = Lunar.GetLeapMonth(year); // 闰月的“月序号”(1~13)，0=无闰月
            leap = lm != 0 && month == lm;
            if (lm != 0 && month >= lm) month--;
        }

        // 日期是否在底层农历支持范围内（1901-02-19 ~ 2100-12-14 附近，以实例常量为准）
        internal static bool InLunarRange(DateTime d)
        {
            return d >= Lunar.MinSupportedDateTime.Date && d <= Lunar.MaxSupportedDateTime.Date;
        }

        // 农历 lunarYear 年 m 月 day 日对应的公历日期（不支持闰月查询）
        public static DateTime LunarDate(int lunarYear, int m, int day)
        {
            DateTime d = CnyDate(lunarYear);
            DateTime hi = Lunar.MaxSupportedDateTime.Date;
            for (int i = 0; i < 400; i++)
            {
                if (d > hi) break; // 扫描越过底层支持上限（2100 农历年尾），按未找到处理
                int yy, mm, dd; bool leap;
                ToLunar(d, out yy, out mm, out leap, out dd);
                if (yy > lunarYear) break;
                if (yy == lunarYear && mm == m && dd == day && !leap) return d;
                d = d.AddDays(1);
            }
            throw new Exception("未找到农历日期 " + lunarYear + "-" + m + "-" + day);
        }

        // lunarYear 年正月初一（春节）公历日期
        public static DateTime CnyDate(int lunarYear)
        {
            DateTime hit;
            if (_cnyCache.TryGetValue(lunarYear, out hit)) return hit;
            DateTime d = new DateTime(lunarYear, 1, 15);
            DateTime hi = Lunar.MaxSupportedDateTime.Date;
            while (d <= new DateTime(lunarYear, 3, 10))
            {
                if (d > hi) break; // 超出底层支持范围（如 2101 春节），按未找到处理（审查 T10）
                int y, m, day; bool leap;
                ToLunar(d, out y, out m, out leap, out day);
                if (y == lunarYear && m == 1 && day == 1 && !leap) { _cnyCache[lunarYear] = d; return d; }
                d = d.AddDays(1);
            }
            throw new Exception("未找到春节 " + lunarYear);
        }

        // ---- 节气 ----

        public static DateTime TermDate(int year, string termName)
        {
            string key = year + termName;
            DateTime dt;
            if (_termCache.TryGetValue(key, out dt)) return dt;
            int idx = Array.IndexOf(TermNames, termName);
            int y = year % 100;
            int day = (int)(y * 0.2422 + TermC[idx]) - y / 4;
            dt = new DateTime(year, TermMonth[idx], day);
            _termCache[key] = dt;
            return dt;
        }

        private static string TermOfDay(DateTime d)
        {
            DateTime[] arr;
            if (!_termYearCache.TryGetValue(d.Year, out arr))
            {
                arr = new DateTime[24];
                for (int i = 0; i < 24; i++) arr[i] = TermDate(d.Year, TermNames[i]);
                _termYearCache[d.Year] = arr;
            }
            for (int i = 0; i < 24; i++)
                if (arr[i] == d.Date) return TermNames[i];
            return null;
        }

        // ---- 干支 ----

        // 干支月以节气为界（寅月从立春起），月干按“五虎遁”由年干推得；
        // 干支年以立春为界。参考：2026-11-02（立冬前）= 丙午年 戊戌月。
        public static string GanZhiMonthName(DateTime d)
        {
            // 12 节：小寒、立春、惊蛰、清明、立夏、芒种、小暑、立秋、白露、寒露、立冬、大雪
            string[] jie = { "小寒", "立春", "惊蛰", "清明", "立夏", "芒种", "小暑", "立秋", "白露", "寒露", "立冬", "大雪" };
            int[] jieMonthIndex = { 11, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }; // 寅=0
            DateTime best = DateTime.MinValue;
            int jieIdx = -1;
            for (int y = d.Year - 1; y <= d.Year; y++)
                for (int i = 0; i < 12; i++)
                {
                    DateTime t = TermDate(y, jie[i]);
                    if (t <= d.Date && t > best) { best = t; jieIdx = i; }
                }
            int m = jieMonthIndex[jieIdx];
            int gzYear = d.Date >= TermDate(d.Year, "立春") ? d.Year : d.Year - 1;
            int ystem = Mod(gzYear - 4, 10);
            int first = (ystem % 5) * 2 + 2; // 五虎遁：甲己→丙寅、乙庚→戊寅、丙辛→庚寅…
            int stem = (first + m) % 10;
            int branch = (2 + m) % 12;
            return Stems[stem] + Branches[branch];
        }

        // ---- 节日 ----

        private static string SolarFestivalName(DateTime d)
        {
            switch (d.Month * 100 + d.Day)
            {
                case 101: return "元旦";
                case 214: return "情人节";
                case 308: return "妇女节";
                case 312: return "植树节";
                case 401: return "愚人节";
                case 501: return "劳动节";
                case 504: return "青年节";
                case 601: return "儿童节";
                case 701: return "建党节";
                case 801: return "建军节";
                case 910: return "教师节";
                case 1001: return "国庆节";
                case 1031: return "万圣节";
                case 1224: return "平安夜";
                case 1225: return "圣诞节";
            }
            if (d.Month == 5 && d.DayOfWeek == DayOfWeek.Sunday && (d.Day - 1) / 7 == 1) return "母亲节";
            if (d.Month == 6 && d.DayOfWeek == DayOfWeek.Sunday && (d.Day - 1) / 7 == 2) return "父亲节";
            try { if (d.Date == TermDate(d.Year, "清明").AddDays(-1)) return "寒食"; } catch { }
            if (d.Month == 11 && d.DayOfWeek == DayOfWeek.Thursday && (d.Day - 1) / 7 == 3) return "感恩节";
            return null;
        }

        private static string LunarFestivalName(DateTime d)
        {
            int y, m, day; bool leap;
            ToLunar(d, out y, out m, out leap, out day);
            if (leap) return null;
            if (m == 1 && day == 1) return "春节";
            if (m == 1 && day == 7) return "人日";
            if (m == 1 && day == 15) return "元宵";
            if (m == 2 && day == 2) return "龙抬头";
            if (m == 3 && day == 3) return "上巳";
            if (m == 5 && day == 5) return "端午";
            if (m == 7 && day == 7) return "七夕";
            if (m == 7 && day == 15) return "中元";
            if (m == 8 && day == 15) return "中秋";
            if (m == 9 && day == 9) return "重阳";
            if (m == 12 && day == 8) return "腊八";
            if (m == 12 && day == 23) return "小年";
            try { if (d.Date == CnyDate(y + 1).AddDays(-1)) return "除夕"; } catch { } // y+1 超出底层范围（如 2100 年末）时跳过
            return null;
        }

        // ---- 法定假日（基础规则与年度调休分离，审查 T11）----
        // 基础法定休日由《全国年节及纪念日放假办法》（2025 年起施行）直接规定，对所有
        // 生效年份恒定：元旦1、春节4(除夕+初一~初三)、清明1、劳动节2(5.1~5.2)、
        // 端午1、中秋1、国庆3(10.1~10.3)，共 13 天。这类日期不随年度安排变化，
        // 不再设上限年（此前硬编码 2025..2026 导致 2027 元旦等被漏标）。
        // 每年单定的只有"调休"（补班/连休安排）——请用 holidays.txt 或在线数据补充，
        // 两者优先级都高于本基础规则（见 Get 的角标逻辑）。
        private const int StatutoryKnownFromYear = 2025; // 新放假办法施行年（此前年份按旧办法，不标注）
        public static bool IsStatutoryRest(DateTime d)
        {
            if (d.Year < StatutoryKnownFromYear) return false;
            if (!InLunarRange(d)) return false; // 底层农历范围外无法换算（审查 T10）
            if (d.Month == 1 && d.Day == 1) return true;    // 元旦
            if (d.Month == 5 && d.Day <= 2) return true;    // 劳动节（5.1~5.2）
            if (d.Month == 10 && d.Day <= 3) return true;   // 国庆（10.1~10.3）
            if (d.Date == TermDate(d.Year, "清明")) return true; // 清明
            int y, m, day; bool leap;
            ToLunar(d, out y, out m, out leap, out day);
            if (leap) return false;
            if (m == 1 && day >= 1 && day <= 3) return true;     // 春节
            try { if (d.Date == CnyDate(y + 1).AddDays(-1)) return true; } catch { } // 除夕（y+1 越界时跳过）
            if (m == 5 && day == 5) return true;                 // 端午
            if (m == 8 && day == 15) return true;                // 中秋
            return false;
        }

        // ---- holidays.txt 自定义 休/班 ----

        public static string OverrideFilePath
        {
            get
            {
                return Path.Combine(AgendaStore.DataDir, "holidays.txt");
            }
        }

        public static void EnsureOverrideFile()
        {
            try
            {
                if (File.Exists(OverrideFilePath)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(OverrideFilePath));
                File.WriteAllText(OverrideFilePath,
                    "# 节假日自定义配置（每年国务院公布调休安排后，在此补充即可）\r\n" +
                    "# 内置规则已自动标注法定假日（元旦/春节/清明/五一/端午/中秋/国庆），无需在此重复。\r\n" +
                    "# 格式：每行一条，以 休 或 班 开头，后跟日期，可带结束日期表示范围：\r\n" +
                    "#   休 2026-10-01 2026-10-08\r\n" +
                    "#   班 2026-09-27\r\n");
            }
            catch { }
        }

        private static void LoadOverrides()
        {
            var dict = new Dictionary<DateTime, string>();
            try
            {
                EnsureOverrideFile();
                foreach (string raw in File.ReadAllLines(OverrideFilePath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2) continue;
                    string tag = parts[0] == "班" ? "班" : (parts[0] == "休" ? "休" : null);
                    if (tag == null) continue;
                    DateTime start, end;
                    if (!DateTime.TryParse(parts[1], out start)) continue;
                    end = parts.Length >= 3 && DateTime.TryParse(parts[2], out end) ? end : start;
                    if (end < start || (end - start).TotalDays > 60) continue;
                    for (DateTime t = start.Date; t <= end.Date; t = t.AddDays(1))
                        dict[t] = tag;
                }
            }
            catch { }
            _overrides = dict;
        }

        private static string OverrideFor(DateTime d)
        {
            if (_overrides == null) LoadOverrides();
            string s;
            if (_overrides.TryGetValue(d.Date, out s)) return s;                    // 手动配置最高
            if (_online != null && _online.TryGetValue(d.Date, out s)) return s;    // 在线数据次之
            return null;
        }

        // holiday-cn 拉取的数据注入日历（B1/N4）：角标 + 节日名
        private static Dictionary<DateTime, string> _onlineNames;
        public static void SetOnlineData(Dictionary<DateTime, string> badges, Dictionary<DateTime, string> names)
        {
            _online = badges;
            _onlineNames = names;
            ClearDiCache();
        }

        // 某天农历（N3：农历生日判定用）。正月=1
        public static void LunarOf(DateTime d, out int y, out int m, out bool leap, out int day)
        {
            ToLunar(d, out y, out m, out leap, out day);
        }

        // 最近一个法定/传统节日（含 today 当天）。从 ClockForm 迁来供时钟提示与
        // 日历详情卡片共用（F1）。仅统计有固定日期的节日，不含普通周末。
        public static bool NextFestival(DateTime today, out DateTime date, out string name)
        {
            DateTime best = DateTime.MaxValue; string bestName = null;
            for (int y = today.Year; y <= today.Year + 1; y++)
            {
                AddCand(ref best, ref bestName, new DateTime(y, 1, 1), "元旦", today);
                AddCand(ref best, ref bestName, TermDate(y, "清明"), "清明", today);
                AddCand(ref best, ref bestName, new DateTime(y, 5, 1), "劳动节", today);
                AddCand(ref best, ref bestName, new DateTime(y, 10, 1), "国庆节", today);
                try
                {
                    AddCand(ref best, ref bestName, LunarDate(y, 1, 1), "春节", today);
                    AddCand(ref best, ref bestName, LunarDate(y, 1, 15), "元宵", today);
                    AddCand(ref best, ref bestName, LunarDate(y, 5, 5), "端午", today);
                    AddCand(ref best, ref bestName, LunarDate(y, 8, 15), "中秋", today);
                    AddCand(ref best, ref bestName, LunarDate(y, 9, 9), "重阳", today);
                }
                catch { }
            }
            if (best == DateTime.MaxValue) { date = today; name = null; return false; }
            date = best; name = bestName; return true;
        }

        private static void AddCand(ref DateTime best, ref string bestName, DateTime d, string n, DateTime today)
        {
            if (d.Date < today || d >= best) return;
            best = d; bestName = n;
        }

        // ---- 应季/天文维度（F5 本土化扩展，通行口径）----

        // 最近一个节气（含 today 当天）。供悬停提示"距 立冬 还有 N 天"
        public static bool NextTerm(DateTime today, out DateTime date, out string name)
        {
            DateTime best = DateTime.MaxValue; string bestName = null;
            for (int y = today.Year; y <= today.Year + 1; y++)
                foreach (string tn in TermNames)
                {
                    DateTime t = TermDate(y, tn);
                    if (t >= today && t < best) { best = t; bestName = tn; }
                }
            if (best == DateTime.MaxValue) { date = today; name = null; return false; }
            date = best; name = bestName; return true;
        }

        // 数九：冬至起九九八十一天；上一年的九九可能延续到 1 月/2 月上旬，查跨两年
        private static readonly string[] JiuNames = { "一九", "二九", "三九", "四九", "五九", "六九", "七九", "八九", "九九" };
        public static string ShuJiu(DateTime d)
        {
            for (int y = d.Year - 1; y <= d.Year; y++)
            {
                DateTime ws;
                try { ws = TermDate(y, "冬至"); } catch { continue; }
                int off = (int)(d.Date - ws).TotalDays;
                if (off >= 0 && off < 81) return JiuNames[off / 9] + " 第" + (off % 9 + 1) + "天";
            }
            return null;
        }

        // 三伏：初伏=夏至起第3个庚日、中伏=初伏满10天起（至末伏前，可能20天）、
        // 末伏=立秋起第1个庚日、每伏10天。锚点校验：2025 初伏=07-20（国务院口径一致）
        private static bool IsGengDay(DateTime d)
        {
            int gz = Mod((int)(d.Date - new DateTime(1949, 10, 1)).Days, 60); // 1949-10-01 = 甲子日
            return gz % 10 == 6; // 庚
        }

        private static DateTime NthGengAfter(DateTime start, int n)
        {
            DateTime d = start.Date;
            for (int i = 0; i < 70; i++, d = d.AddDays(1))
                if (IsGengDay(d) && --n == 0) return d;
            return start.Date;
        }

        public static string SanFu(DateTime d)
        {
            DateTime xz;
            try { xz = TermDate(d.Year, "夏至"); } catch { return null; }
            DateTime chu = NthGengAfter(xz, 3);
            DateTime mo;
            try { mo = NthGengAfter(TermDate(d.Year, "立秋"), 1); } catch { return null; }
            DateTime zhong = chu.AddDays(10);
            if (d.Date >= chu && d < zhong) return "初伏 第" + ((int)(d - chu).Days + 1) + "天";
            if (d.Date >= zhong && d < mo) return "中伏 第" + ((int)(d - zhong).Days + 1) + "天";
            if (d.Date >= mo && d < mo.AddDays(10)) return "末伏 第" + ((int)(d - mo).Days + 1) + "天";
            return null;
        }

        // 七十二候：每节气三候、自节气日起每候约 5 天（通行物候口径，顺序与 TermNames 一致）
        private static readonly string[][] HouTable = {
            new[]{ "雁北乡", "鹊始巢", "雉始雊" },       // 小寒
            new[]{ "鸡始乳", "征鸟厉疾", "水泽腹坚" },   // 大寒
            new[]{ "东风解冻", "蛰虫始振", "鱼陟负冰" }, // 立春
            new[]{ "獭祭鱼", "候雁北", "草木萌动" },     // 雨水
            new[]{ "桃始华", "仓庚鸣", "鹰化为鸠" },     // 惊蛰
            new[]{ "玄鸟至", "雷乃发声", "始电" },       // 春分
            new[]{ "桐始华", "田鼠化为鴽", "虹始见" },   // 清明
            new[]{ "萍始生", "鸣鸠拂其羽", "戴胜降于桑" }, // 谷雨
            new[]{ "蝼蝈鸣", "蚯蚓出", "王瓜生" },       // 立夏
            new[]{ "苦菜秀", "靡草死", "麦秋至" },       // 小满
            new[]{ "螳螂生", "鵙始鸣", "反舌无声" },     // 芒种
            new[]{ "鹿角解", "蜩始鸣", "半夏生" },       // 夏至
            new[]{ "温风至", "蟋蟀居壁", "鹰始鸷" },     // 小暑
            new[]{ "腐草为萤", "土润溽暑", "大雨时行" }, // 大暑
            new[]{ "凉风至", "白露降", "寒蝉鸣" },       // 立秋
            new[]{ "鹰乃祭鸟", "天地始肃", "禾乃登" },   // 处暑
            new[]{ "鸿雁来", "玄鸟归", "群鸟养羞" },     // 白露
            new[]{ "雷始收声", "蛰虫坯户", "水始涸" },   // 秋分
            new[]{ "鸿雁来宾", "雀入大水为蛤", "菊有黄华" }, // 寒露
            new[]{ "豺乃祭兽", "草木黄落", "蛰虫咸俯" }, // 霜降
            new[]{ "水始冰", "地始冻", "雉入大水为蜃" }, // 立冬
            new[]{ "虹藏不见", "天气上腾", "闭塞成冬" }, // 小雪
            new[]{ "鹖鴠不鸣", "虎始交", "荔挺出" },     // 大雪
            new[]{ "蚯蚓结", "麋角解", "水泉动" },       // 冬至
        };

        public static string Hou(DateTime d)
        {
            for (int y = d.Year - 1; y <= d.Year; y++)
            {
                DateTime[] arr;
                try
                {
                    arr = new DateTime[24];
                    for (int i = 0; i < 24; i++) arr[i] = TermDate(y, TermNames[i]);
                }
                catch { continue; }
                for (int i = 0; i < 24; i++)
                {
                    DateTime start = arr[i];
                    DateTime end;
                    try { end = i < 23 ? arr[i + 1] : TermDate(y + 1, TermNames[0]); }
                    catch { continue; }
                    if (d >= start && d < end)
                    {
                        int seg = Math.Min(2, (int)((d.Date - start).Days / 5));
                        return HouTable[i][seg];
                    }
                }
            }
            return null;
        }

        // 月相：按农历日的近似口径（朔/上弦/望/下弦 + 盈亏），天文精确时刻有数小时级偏差
        public static string MoonPhase(DateTime d)
        {
            // 审查 R07：底层农历支持范围外的日期直接调用 LunarOf 会抛越界
            if (!InLunarRange(d)) return null;
            int ly, lm, ld; bool leap;
            LunarOf(d, out ly, out lm, out leap, out ld);
            if (ld == 1) return "新月（朔）";
            if (ld == 30) return "晦月";
            if (ld <= 6) return "娥眉月";
            if (ld <= 8) return "上弦月";
            if (ld <= 14) return "盈凸月";
            if (ld <= 16) return "满月（望）";
            if (ld <= 21) return "亏凸月";
            if (ld <= 23) return "下弦月";
            return "残月";
        }

        // ---- 二十八星宿（F6）：每日一宿循环。锚点：1986-05-29（癸酉日）= 斗木獬
        // （lunar 系列库文档示例值，与既有干支日链一致校核）。四象：0-6 东方苍龙、
        // 7-13 北方玄武、14-20 西方白虎、21-27 南方朱雀
        private static readonly string[] XiuNames = { "角", "亢", "氐", "房", "心", "尾", "箕", "斗", "牛", "女", "虚", "危", "室", "壁", "奎", "娄", "胃", "昴", "毕", "觜", "参", "井", "鬼", "柳", "星", "张", "翼", "轸" };
        private static readonly string[] XiuAnimals = { "木蛟", "金龙", "土貉", "日兔", "月狐", "火虎", "水豹", "木獬", "金牛", "土蝠", "日鼠", "月燕", "火猪", "水貐", "木狼", "金狗", "土雉", "日鸡", "月乌", "火猴", "水猿", "木犴", "金羊", "土獐", "日马", "月鹿", "火蛇", "水蚓" };
        private static readonly string[] XiuRegions = { "东方苍龙", "北方玄武", "西方白虎", "南方朱雀" };
        private static readonly DateTime XiuAnchor = new DateTime(1986, 5, 29); // 斗（下标 7）

        private static int XiuIndex(DateTime d)
        {
            return Mod((int)(d.Date - XiuAnchor).Days + 7, 28);
        }

        // 值宿名（如 毕月乌）
        public static string Xiu(DateTime d)
        {
            int i = XiuIndex(d);
            return XiuNames[i] + XiuAnimals[i];
        }

        // 所属四象（如 西方白虎）
        public static string XiuRegion(DateTime d)
        {
            return XiuRegions[XiuIndex(d) / 7];
        }

        // 每日一言（古典名句，"名句|作者"，按日期确定性轮换）
        private static readonly string[] Quotes = {
            "岁月不居，时节如流|孔融",
            "逝者如斯夫，不舍昼夜|孔子",
            "一寸光阴一寸金，寸金难买寸光阴|王贞白",
            "盛年不重来，一日难再晨|陶渊明",
            "莫等闲，白了少年头，空悲切|岳飞",
            "少壮不努力，老大徒伤悲|《长歌行》",
            "黑发不知勤学早，白首方悔读书迟|颜真卿",
            "明日复明日，明日何其多|钱福",
            "人间有味是清欢|苏轼",
            "采菊东篱下，悠然见南山|陶渊明",
            "海内存知己，天涯若比邻|王勃",
            "会当凌绝顶，一览众山小|杜甫",
            "大鹏一日同风起，扶摇直上九万里|李白",
            "长风破浪会有时，直挂云帆济沧海|李白",
            "沉舟侧畔千帆过，病树前头万木春|刘禹锡",
            "山重水复疑无路，柳暗花明又一村|陆游",
            "纸上得来终觉浅，绝知此事要躬行|陆游",
            "问渠那得清如许，为有源头活水来|朱熹",
            "不畏浮云遮望眼，自缘身在最高层|王安石",
            "欲穷千里目，更上一层楼|王之涣",
            "随风潜入夜，润物细无声|杜甫",
            "谁言寸草心，报得三春晖|孟郊",
            "独在异乡为异客，每逢佳节倍思亲|王维",
            "但愿人长久，千里共婵娟|苏轼",
            "海上生明月，天涯共此时|张九龄",
            "露从今夜白，月是故乡明|杜甫",
            "春风又绿江南岸，明月何时照我还|王安石",
            "等闲识得东风面，万紫千红总是春|朱熹",
            "最是一年春好处，绝胜烟柳满皇都|韩愈",
            "接天莲叶无穷碧，映日荷花别样红|杨万里",
            "小荷才露尖尖角，早有蜻蜓立上头|杨万里",
            "停车坐爱枫林晚，霜叶红于二月花|杜牧",
            "忽如一夜春风来，千树万树梨花开|岑参",
            "晚来天欲雪，能饮一杯无|白居易",
            "柴门闻犬吠，风雪夜归人|刘长卿",
            "千磨万击还坚劲，任尔东西南北风|郑燮",
            "粉骨碎身浑不怕，要留清白在人间|于谦",
            "天生我材必有用，千金散尽还复来|李白",
            "老骥伏枥，志在千里|曹操",
            "路漫漫其修远兮，吾将上下而求索|屈原",
            "天行健，君子以自强不息|《周易》",
            "静以修身，俭以养德|诸葛亮",
            "博观而约取，厚积而薄发|苏轼",
            "业精于勤，荒于嬉|韩愈",
            "读书破万卷，下笔如有神|杜甫",
            "知之者不如好之者，好之者不如乐之者|孔子",
            "千里之行，始于足下|老子",
            "不积跬步，无以至千里|荀子",
        };

        public static string DailyQuote(DateTime d)
        {
            if (Quotes.Length == 0) return null;
            string q = Quotes[Mod((d.DayOfYear - 1) + Mod(d.Year, Quotes.Length), Quotes.Length)];
            int bar = q.LastIndexOf('|');
            if (bar <= 0) return q;
            return "「" + q.Substring(0, bar) + "」—— " + q.Substring(bar + 1);
        }

        // 角标原因（N4）：在线数据携带的节日名 > 当天节日 > 内置法定名 > 周末/补班
        public static string BadgeReason(DateTime d, string badge, string festival)
        {
            if (badge == null) return null;
            string n;
            if (_onlineNames != null && _onlineNames.TryGetValue(d.Date, out n) && !string.IsNullOrEmpty(n)) return n;
            if (festival != null) return festival;
            if (badge == "休")
            {
                string s = StatutoryName(d);
                if (s != null) return s;
                if (d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday) return "周末";
            }
            return badge == "班" ? "调休补班" : null;
        }

        // 内置法定假日对应的节日名（仅对 IsStatutoryRest=true 的日子有意义）。
        // 审查 S06：范围上界附近（如 2100-05-02）不能去查"下一年春节"——那会越过
        // 底层农历支持上限抛"未找到春节 2101"。先按固定日期覆盖，再查农历节日，
        // 且下一年查询一律带范围保护
        private static string StatutoryName(DateTime d)
        {
            if (!IsStatutoryRest(d)) return null;
            if (d.Month == 1 && d.Day == 1) return "元旦";
            if (d.Month == 5 && d.Day <= 2) return "劳动节";       // 5.1~5.2 都是法定休息
            if (d.Month == 10 && d.Day <= 3) return "国庆节";      // 10.1~10.3 都是法定休息
            if (d.Date == TermDate(d.Year, "清明")) return "清明";
            int y, m, day; bool leap;
            ToLunar(d, out y, out m, out leap, out day);
            if (leap) return null;
            if (m == 1 && day >= 1 && day <= 3) return "春节";
            try
            {
                // 除夕 = 下一农历年正月初一的前一天；下一年越界时跳过（审查 S06）
                if (d.Date == CnyDate(y + 1).AddDays(-1)) return "除夕";
            }
            catch { }
            if (m == 5 && day == 5) return "端午";
            if (m == 8 && day == 15) return "中秋";
            return null;
        }

        // ISO-8601 周数（周一为一周起始、含首个周四的周为第 1 周）
        public static int IsoWeek(DateTime d)
        {
            return CultureInfo.InvariantCulture.Calendar.GetWeekOfYear(d, CalendarWeekRule.FirstFourDayWeek, DayOfWeek.Monday);
        }

        // 解析 holiday-cn（NateScarlet/holiday-cn）年度 JSON：
        // {"days":[{"name":"元旦","date":"2027-01-01","isOffDay":true},...]}
        // 名称写入 names（N4 悬停提示用）
        private static readonly Regex HolidayCnRx = new Regex(
            "\"name\"\\s*:\\s*\"([^\"]*)\"\\s*,\\s*\"date\"\\s*:\\s*\"(\\d{4}-\\d{2}-\\d{2})\"\\s*,\\s*\"isOffDay\"\\s*:\\s*(true|false)",
            RegexOptions.Compiled);

        public static Dictionary<DateTime, string> ParseHolidayCn(string json, Dictionary<DateTime, string> names)
        {
            var dict = new Dictionary<DateTime, string>();
            if (json == null) return dict;
            foreach (Match m in HolidayCnRx.Matches(json))
            {
                DateTime d;
                if (!DateTime.TryParseExact(m.Groups[2].Value, "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) continue;
                dict[d.Date] = m.Groups[3].Value == "true" ? "休" : "班";
                if (names != null && !names.ContainsKey(d.Date)) names[d.Date] = m.Groups[1].Value;
            }
            return dict;
        }

        // 面板每次打开时刷新一次配置文件
        public static void ReloadOverrides()
        {
            _overrides = null;
            ClearDiCache();
        }

        private static int Mod(int a, int b)
        {
            int r = a % b;
            return r < 0 ? r + b : r;
        }
    }

    // ============================ 黄历 ============================

    // 日期详情卡片（F1）的黄历内容：十二建星宜忌、冲煞、纳音五行、值神黄道黑道。
    // 全部由干支纯算法推得，零依赖、不联网；采用通行简明黄历口径，供日常参考。
    internal static class Almanac
    {
        // 六十甲子纳音表（两甲子一组，组序 = 干支序 / 2）
        private static readonly string[] NayinTable = {
            "海中金", "炉中火", "大林木", "路旁土", "剑锋金", "山头火", "涧下水", "城头土", "白蜡金", "杨柳木",
            "泉中水", "屋上土", "霹雳火", "松柏木", "长流水", "沙中金", "山下火", "平地木", "壁上土", "金箔金",
            "覆灯火", "天河水", "大驿土", "钗钏金", "桑柘木", "大溪水", "沙中土", "天上火", "石榴木", "大海水" };

        private static readonly string[] Officers = { "建", "除", "满", "平", "定", "执", "破", "危", "成", "收", "开", "闭" };

        // 十二建星通行简明宜忌
        private static readonly string[] OfficerYi = {
            "出行 上任 会友 上书 见工",   // 建
            "祭祀 祈福 嫁娶 出行 求医",   // 除
            "祈福 嫁娶 开市 移徙",         // 满
            "修饰垣墙 平治道涂",           // 平
            "祭祀 嫁娶 纳采 订盟",         // 定
            "捕捉 祈福 祭祀 嫁娶",         // 执
            "破屋 坏垣 求医 治病",         // 破
            "祭祀 祈福 安床",             // 危
            "开市 嫁娶 移徙 上任 修造",   // 成
            "纳财 开市 交易 入学",         // 收
            "开业 上任 修造 移徙",         // 开
            "安葬 修坟 筑堤 补垣",         // 闭
        };
        private static readonly string[] OfficerJi = {
            "动土 开仓 嫁娶 造船",         // 建
            "开市 动土 安葬",             // 除
            "上任 求医 安葬",             // 满
            "祈福 嫁娶 开市",             // 平
            "诉讼 出行 移徙",             // 定
            "出行 开市 移徙 安葬",         // 执
            "诸事不宜",                   // 破
            "登高 行船 出行 嫁娶",         // 危
            "诉讼 安葬",                   // 成
            "安葬 出行 破土",             // 收
            "安葬 破土 诉讼",             // 开
            "开市 出行 移徙 诉讼",         // 闭
        };

        // 十二值神（天将）；黄道：青龙 明堂 金匮 天德 玉堂 司命
        private static readonly string[] ZhiShenNames = { "青龙", "明堂", "天刑", "朱雀", "金匮", "天德", "白虎", "玉堂", "天牢", "玄武", "司命", "勾陈" };
        private static readonly bool[] ZhiShenYellow = { true, true, false, false, true, true, false, true, false, false, true, false };
        // 值神起诀：子午月起申、丑未月起戌、寅申月起子、卯酉月起寅、辰戌月起辰、巳亥月起午（下标=月支）
        private static readonly int[] ZhiShenStart = { 8, 10, 0, 2, 4, 6, 8, 10, 0, 2, 4, 6 };
        // 煞方按日支三合组：申子辰→南、巳酉丑→东、寅午戌→北、亥卯未→西（下标=日支%4）
        private static readonly string[] ShaDir = { "南", "东", "北", "西" };

        // 六十甲子序（甲子=0 … 癸亥=59）
        public static int GanZhiIndex(string ganzhi)
        {
            if (ganzhi == null || ganzhi.Length < 2) return -1;
            int s = Array.IndexOf(CalendarData.Stems, ganzhi[0].ToString());
            int b = Array.IndexOf(CalendarData.Branches, ganzhi[1].ToString());
            if (s < 0 || b < 0) return -1;
            for (int k = 0; k < 6; k++) { int i = s + 10 * k; if (i % 12 == b) return i; }
            return -1;
        }

        private static string Gz(int i) { return CalendarData.Stems[i % 10] + CalendarData.Branches[i % 12]; }

        // 纳音五行（如 庚辰 → 白蜡金）
        public static string Nayin(string ganzhiDay)
        {
            int i = GanZhiIndex(ganzhiDay);
            return i < 0 ? null : NayinTable[i / 2];
        }

        // 冲煞（如 甲申 → "冲虎（甲寅）· 煞南"）：冲=地支相隔六位（干支序+30），煞方由日支三合组定
        public static string ChongSha(string ganzhiDay)
        {
            int i = GanZhiIndex(ganzhiDay);
            if (i < 0) return null;
            int c = (i + 30) % 60;
            return "冲" + CalendarData.Animals[c % 12] + "（" + Gz(c) + "）· 煞" + ShaDir[(i % 12) % 4];
        }

        // 十二建星：日支对月支（月建）顺排（如 甲子日 酉月 → 平）
        public static string Officer(string ganzhiDay, string ganzhiMonth)
        {
            int db = Branch(ganzhiDay), mb = Branch(ganzhiMonth);
            if (db < 0 || mb < 0) return null;
            return Officers[Mod(db - mb, 12)];
        }

        public static string Yi(string officer)
        {
            int i = Array.IndexOf(Officers, officer ?? "");
            return i < 0 ? null : OfficerYi[i];
        }

        public static string Ji(string officer)
        {
            int i = Array.IndexOf(Officers, officer ?? "");
            return i < 0 ? null : OfficerJi[i];
        }

        // 值神（十二天将）+ 黄道/黑道（如 甲子日 酉月 → 司命，黄道）
        public static string ZhiShen(string ganzhiDay, string ganzhiMonth, out bool yellow)
        {
            yellow = false;
            int db = Branch(ganzhiDay), mb = Branch(ganzhiMonth);
            if (db < 0 || mb < 0) return null;
            int off = Mod(db - ZhiShenStart[mb], 12);
            yellow = ZhiShenYellow[off];
            return ZhiShenNames[off];
        }

        // ---- 黄历扩充维度（通行口诀，供日常参考，非权威择日）----

        // 喜神方位歌：甲己东北、乙庚西北(乾)、丙辛西南(坤)、丁壬正南(离)、戊癸东南(巽)，按日干
        private static readonly string[] XiShenDir = { "东北", "西北", "西南", "正南", "东南" };
        public static string XiShen(string ganzhiDay)
        {
            int s = Stem(ganzhiDay);
            return s < 0 ? null : XiShenDir[s % 5]; // 甲己/乙庚/丙辛/丁壬/戊癸 同组（模 5 配对）
        }

        // 财神方位歌：甲乙东北、丙丁西南、戊己正北、庚辛正东、壬癸正南，按日干
        private static readonly string[] CaiShenDir = { "东北", "西南", "正北", "正东", "正南" };
        public static string CaiShen(string ganzhiDay)
        {
            int s = Stem(ganzhiDay);
            return s < 0 ? null : CaiShenDir[s / 2];
        }

        // 彭祖百忌：十天干/十二地支各一句
        private static readonly string[] PengZuStems = { "甲不开仓", "乙不栽植", "丙不修灶", "丁不剃头", "戊不受田", "己不破券", "庚不经络", "辛不合酱", "壬不汲水", "癸不词讼" };
        private static readonly string[] PengZuBranches = { "子不问卜", "丑不冠带", "寅不祭祀", "卯不穿井", "辰不哭泣", "巳不远行", "午不苫盖", "未不服药", "申不安床", "酉不会客", "戌不吃犬", "亥不嫁娶" };
        public static string PengZu(string ganzhiDay)
        {
            int s = Stem(ganzhiDay), b = Branch(ganzhiDay);
            if (s < 0 || b < 0) return null;
            return PengZuStems[s] + " · " + PengZuBranches[b];
        }

        // 时柱（五鼠遁）：甲己日起甲子时、乙庚日起丙子时…；23:00-00:59 为子时
        private static readonly int[] HourStemStart = { 0, 2, 4, 6, 8, 0, 2, 4, 6, 8 }; // 甲己→甲、乙庚→丙、丙辛→戊、丁壬→庚、戊癸→壬
        public static string HourPillar(string ganzhiDay, int hour)
        {
            int s = Stem(ganzhiDay);
            if (s < 0 || hour < 0 || hour > 23) return null;
            int branch = (hour + 1) / 2 % 12; // 子=23:00~00:59
            return CalendarData.Stems[(HourStemStart[s] + branch) % 10] + CalendarData.Branches[branch];
        }

        // 时辰名（0-23 点 → 十二时辰）
        public static string HourName(int hour)
        {
            if (hour < 0 || hour > 23) return null;
            return CalendarData.Branches[(hour + 1) / 2 % 12];
        }

        private static int Stem(string ganzhi)
        {
            return ganzhi != null && ganzhi.Length >= 1 ? Array.IndexOf(CalendarData.Stems, ganzhi[0].ToString()) : -1;
        }

        private static int Branch(string ganzhi)
        {
            return ganzhi != null && ganzhi.Length >= 2 ? Array.IndexOf(CalendarData.Branches, ganzhi[1].ToString()) : -1;
        }

        private static int Mod(int x, int m) { x %= m; return x < 0 ? x + m : x; }
    }

    // ============================ 主时区 ============================

    // F3：主时区可指定（默认北京时间），任务栏时钟、日历面板、日程提醒全部跟随。
    // 特殊 Id "Local" = 跟随本机时区；settings.ini 里的 Id 失效（系统升级改名、
    // 手改错字等）时回退北京时间，绝不抛异常。结果按 Id 缓存，设置变更即切换。
    internal static class MainClock
    {
        public const string LocalMarker = "Local";
        private static TimeZoneInfo _zone;
        private static string _requested;
        private static readonly TimeZoneInfo Fallback = SafeFind("China Standard Time") ?? TimeZoneInfo.Utc;

        public static TimeZoneInfo Zone
        {
            get
            {
                string id = Settings.MainTzId;
                if (_zone == null || _requested != id) { _requested = id; _zone = Resolve(id); }
                return _zone;
            }
        }

        // 主时区的当前时间（时钟/面板/提醒统一入口）
        public static DateTime Now { get { return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Zone); } }

        private static TimeZoneInfo Resolve(string id)
        {
            if (id == LocalMarker) { try { return TimeZoneInfo.Local; } catch { } }
            return SafeFind(id) ?? Fallback;
        }

        private static TimeZoneInfo SafeFind(string id)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch { return null; }
        }
    }

    // ============================ 本机时间 ============================

    // F2：本机时区与主时区不同时提供本机时间行；一致（时区相同或偏移相同）
    // 返回 Distinct=false，各显示处自动隐藏，避免主时钟与本机行重复显示同样时间。
    internal static class LocalClock
    {
        public static bool Distinct
        {
            get
            {
                try
                {
                    TimeZoneInfo main = MainClock.Zone;
                    if (string.Equals(main.Id, TimeZoneInfo.Local.Id, StringComparison.OrdinalIgnoreCase)) return false;
                    return main.GetUtcOffset(DateTime.UtcNow) != TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow);
                }
                catch { return false; }
            }
        }

        // 面板头部大时间右侧（紧凑）
        public static string ShortText { get { return "本地 " + DateTime.Now.ToString("HH:mm"); } }

        // 悬停提示（完整）
        public static string PanelText { get { return "本地时间 " + DateTime.Now.ToString("HH:mm"); } }

        // 三处显示统一开关：设置开关 + 时区确实不同
        public static bool Enabled { get { return Settings.ShowLocalClock && Distinct; } }
    }

    // ============================ 任务栏停靠几何 ============================

    // 停靠边检测与时钟定位的纯几何函数（--selftest 用合成矩形校验四边）。
    // Windows 10 原生支持上下左右停靠；Windows 11 需 ExplorerPatcher 等工具，
    // 但 Shell_TrayWnd 的窗口矩形在任意停靠下都真实可用，检测即以此为准。
    internal enum DockEdge { Bottom = 0, Top = 1, Left = 2, Right = 3 }

    internal static class TaskbarLayout
    {
        // --pretend-dock:left|top|right 调试入口：强制按指定停靠边定位（null=自动检测）
        internal static DockEdge? PretendDock;

        [DllImport("user32.dll")] private static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        // Win10 原生任务栏（build < 22000）时钟不在任务栏最右端——右侧还有“操作中心”
        // 按钮（实测 150% DPI 下整体 80 物理像素 = 64 逻辑像素），右端锚定会盖错目标；
        // Win11 时钟贴右缘，不预留。ExplorerPatcher 的 Win10 式任务栏无此判定也能靠实测纠正。
        // 注意不能直接用 Environment.OSVersion：csc 编译的 exe 无 supportedOS 清单时
        // 兼容性垫片会谎报为 6.2.9200（build 9200），Win11 也被误判成 Win10、错误预留
        // 64px 导致覆盖右移露原生钟（实测 Win11 26200 en-US 必现）——改读注册表真实版本。
        private static readonly bool Win10Style = DetectWin10StyleTaskbar();
        internal static bool Win10StyleTaskbar { get { return Win10Style; } }

        private static bool DetectWin10StyleTaskbar()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    object v = k != null ? k.GetValue("CurrentBuildNumber") : null;
                    int build;
                    if (v != null && int.TryParse(v.ToString(), out build)) return build < 22000;
                }
            }
            catch { }
            return Environment.OSVersion.Version.Build < 22000; // 注册表读不到再退回（可能被垫片谎报）
        }

        // 当前任务栏矩形 + 停靠边；找不到任务栏返回 false（dock 回退 Bottom）
        internal static bool Current(out Rectangle tray, out DockEdge dock)
        {
            tray = Rectangle.Empty;
            dock = PretendDock ?? DockEdge.Bottom;
            IntPtr trayHwnd = FindWindow("Shell_TrayWnd", null);
            if (trayHwnd == IntPtr.Zero) return false;
            RECT tr;
            GetWindowRect(trayHwnd, out tr);
            tray = Rectangle.FromLTRB(tr.Left, tr.Top, tr.Right, tr.Bottom);
            if (PretendDock.HasValue) return true;
            dock = Detect(tray, Screen.PrimaryScreen.Bounds);
            return true;
        }

        // 纯函数：窄条为垂直停靠（左/右），再按贴哪条屏幕边定左右；横条同理分顶底
        public static DockEdge Detect(Rectangle tray, Rectangle screen)
        {
            bool vertical = tray.Width < tray.Height;
            if (vertical)
                return (tray.Left - screen.Left) <= (screen.Right - tray.Right) ? DockEdge.Left : DockEdge.Right;
            return (tray.Top - screen.Top) <= (screen.Bottom - tray.Bottom) ? DockEdge.Top : DockEdge.Bottom;
        }

        // 纯函数：无实测矩形时的系统时钟几何估算。
        // 水平停靠（顶/底）：右端锚定、垂直居中（公式对顶栏天然成立）；win10Style=true 时
        //   先预留时钟右侧的托盘通知带（操作中心按钮），否则整体右偏盖错目标（Win10 实测偏 68px）。
        // 垂直停靠（左/右）：水平居中、底部锚定（系统时钟在侧边栏底部）。
        public static Rectangle GuessClockRect(Rectangle tray, DockEdge dock, bool win10Style)
        {
            float k = Math.Min(tray.Width, tray.Height) / 48f;
            int w = (int)(92 * k), h = (int)(42 * k), m = (int)(10 * k);
            bool horizontal = dock == DockEdge.Bottom || dock == DockEdge.Top;
            int reserve = win10Style && horizontal ? (int)(64 * k) : 0;
            if (!horizontal)
            {
                // 窄栏：估算宽度超过栏宽时收窄并钳在栏内（仅兜底初值，实测结果稍后精调）
                int x = tray.Left + (tray.Width - w) / 2;
                if (w > tray.Width - 4) { w = Math.Max(20, tray.Width - 8); x = tray.Left + 4; }
                return new Rectangle(x, tray.Bottom - m - h, w, h);
            }
            return new Rectangle(tray.Right - reserve - m - w, tray.Top + (tray.Height - h) / 2, w, h);
        }

        // 纯函数：覆盖窗目标位置。水平停靠=右锚+垂直居中（原逻辑，加边钳制）；
        // 垂直停靠=底锚+水平居中；均尽量钳制在任务栏矩形内。
        // Win11 水平停靠且内容比原生钟宽（秒+星期行远宽于原生钟槽位）时不再向左扩——
        // 左邻就是音量/网络等托盘图标，实测压盖后图标只剩残臂（26200 zh-CN）；
        // 改为左缘最多越过原生钟左缘 4px，其余宽度向右扩（盖时钟右侧的通知铃带），
        // 全宽放不下（铃带也不够）时仍回右锚兜底。Win10 时钟右侧是操作中心按钮，
        // 向右扩会盖掉它，维持原右锚行为。
        public static Rectangle FitTarget(Rectangle r, Rectangle tray, DockEdge dock, int w, int h, bool win10Style)
        {
            if (dock == DockEdge.Left || dock == DockEdge.Right)
            {
                int bottom = Math.Min(r.Bottom + 4, tray.Bottom - 1);
                int x = r.X + r.Width / 2 - w / 2;
                x = Math.Max(tray.Left + 1, Math.Min(x, tray.Right - w - 1));
                return new Rectangle(x, bottom - h, w, h);
            }
            int right = Math.Min(r.Right + 4, tray.Right - 1);
            int y = r.Top + r.Height / 2 - h / 2;
            y = Math.Max(tray.Top + 1, Math.Min(y, tray.Bottom - h - 1));
            int left = right - w;
            if (!win10Style && w > r.Width + 10 && left < r.Left - 4)
            {
                int shifted = r.Left - 4;
                if (shifted + w <= tray.Right - 2) left = shifted;
            }
            return new Rectangle(left, y, w, h);
        }
    }

    // ============================ 日历面板 ============================

    internal sealed class CalendarPanel : Form
    {
        private static readonly string[] WeekNames = { "一", "二", "三", "四", "五", "六", "日" };
        private static readonly string[] WeekFull = { "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六" };

        private DateTime _selected;   // 头部展示的日期
        private DateTime _viewMonth;  // 视口顶块对应的月份（吸附完成后与滚动零偏移对齐）
        private readonly Timer _timer = new Timer();
        private float _s = 1f;
        private int _pad, _headerH, _titleH, _weekH, _cellH, _cellW, _footerH;
        private int _offDate, _offInfo; // 头部日期行/农历行距头部顶端的物理偏移（按字体行高算得）
        private Font _fTime, _fDate, _fInfo, _fWeek, _fDay, _fSmall, _fFoot;
        private Font _fIcon;                     // Segoe 图标字体（添加/编辑日程小图标），可能为 null
        private Font _fSection;                  // 小节标题粗体（日程/黄历 + 宜/忌标签）
        private Rectangle _btnToday, _btnAgenda;
        private Rectangle _viewport;             // 滚动视口（月块卡片流区域，mode0 的可见范围）
        private int _viewportH;                  // 视口高（构造时按 DPI 定）
        private int _pickMode;      // 中部层级：0=月块卡片流 1=选月 2=选年（十年区）3=近期日程列表
        private int _pickYear;      // 选月/选年视图浏览的年份
        private int _scrollOffset;               // 滚动像素偏移（块 k 顶部 y = k*STEP - offset；吸附后归零）
        private int _hot = -1;      // 悬停：-1 无 4=回到今天 5=近期日程 10+i=选择器格子 200+i=列表行
        private DateTime _hotDate = DateTime.MinValue; // 月块日格悬停（按日期，滚动后不易错位）
        private DateTime _lastWheel = DateTime.MinValue; // 最近滚轮时间（900ms 内显示月份提示浮层）
        private readonly Timer _anim = new Timer();       // 16ms 吸附动画（仅动画期间开启）
        private int _animFrom, _animTo;                   // 吸附动画起止偏移
        private DateTime _animStart;                      // 吸附动画起始时刻
        private DateTime _todayCache = DateTime.MinValue; // 帧级今天缓存（Now() 每格调用是时区转换）
        private int _wkCol;         // 周数列宽（B2，设置可关）
        private ToolTip _tipPanel;  // 日程/角标悬停提示（B4/N4）
        private DateTime _tipDay = DateTime.MinValue;
        private AgendaEditor _editor; // 日程编辑窗（B4）
        private bool _editOpen;       // 编辑期间面板不因失焦关闭
        private List<AgendaItem> _listItems; // 近期日程列表数据（N2）
        private int _listScroll;             // 列表滚过的行数
        private bool _hasLocal;              // 头部本机时间（F2，本机时区≠主时区才有，画在大时间右侧）
        private int _calW;                   // 月历区宽度（卡片开合前的面板宽）
        private int _calX;                   // 月历区在窗内的 x 偏移（详情卡片开在另一侧时 > 0）
        private bool _cardOpen;              // 日期详情卡片（F1，优效日历式侧弹卡）
        private DateTime _cardDay;
        private int _cardSide = -1;          // 卡片展开方向：-1=左侧（默认） 1=右侧（面板停靠左下时）
        private int _cardW;                  // 卡片宽（Scale 后）
        private Rectangle _cardRect;         // 卡片矩形（窗内坐标；收起时 Empty）
        private Rectangle _btnCardPrev, _btnCardNext, _btnCardClose, _btnCardEdit;
        private int _cardHot;                // 卡片悬停：0无 1=‹ 2=› 3=× 4=编辑日程
        // 日格点击节奏：短时间重复点同一天 = 连点浏览，卡片保持打开不闪收
        // （>650ms 的从容第二次单击才收起）。
        private DateTime _lastGridClick = DateTime.MinValue;
        private DateTime _lastGridClickDay = DateTime.MinValue;

        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        // 配色由 PanelPalette 按主题/强调色生成（C1/C3）
        private PanelPalette P;
        private Color _cText, _cSub, _cRed, _cBlue, _cGood, _cAccent, _cDim,
            _cDimSub, _cSubLunar, _cSelBg, _cHover, _cBtnBg, _cBtnHot,
            _cBorder, _cRestBg, _cRestFg, _cWorkBg, _cWorkFg, _cDot;

        public CalendarPanel()
        {
            Icon = AppIcon.Shared;          // Alt-Tab 处显示品牌图标
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            DoubleBuffered = true;

            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) _s = g.DpiX / 96f;

            // 主题与强调色（C1/C3）——面板每次打开重建，改设置后下次打开即生效
            Settings.Load();
            P = PanelPalette.Load();
            BackColor = P.Back;
            _cText = P.Text; _cSub = P.Sub; _cRed = P.Red; _cBlue = P.Blue; _cGood = P.Good; _cAccent = P.Accent; _cDim = P.Dim;
            _cDimSub = P.DimSub; _cSubLunar = P.SubLunar; _cSelBg = P.SelBg; _cHover = P.Hover;
            _cBtnBg = P.BtnBg; _cBtnHot = P.BtnHot; _cBorder = P.Border; _cDot = P.Dot;
            _cRestBg = P.RestBg; _cRestFg = P.RestFg; _cWorkBg = P.WorkBg; _cWorkFg = P.WorkFg;

            // 字体先行创建：头部三行按字体实际行高排版，固定 y 偏移在换字体/DPI 下会失真
            // （与 kimi-cli 讨论结论：y时间=12，y日期=y时间+H时间+4，y农历=y日期+H日期+2，
            //   头部高=y农历+H农历+6，各间隙为常量、行高用 MeasureText 实测）
            _fTime = new Font("Segoe UI Semibold", 19F);
            _fDate = new Font("Microsoft YaHei UI", 10.5F);
            _fInfo = new Font("Microsoft YaHei UI", 9F);
            _fWeek = new Font("Microsoft YaHei UI", 9.5F);
            _fDay = new Font("Segoe UI", 10.5F, FontStyle.Bold);
            _fSmall = new Font("Microsoft YaHei UI", 8.5F);
            _fFoot = new Font("Microsoft YaHei UI", 9.5F);
            _fIcon = MakeIconFont(10F);
            _fSection = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
            int hTime = TextRenderer.MeasureText("00:00:00", _fTime).Height;
            int hDate = TextRenderer.MeasureText("2026年11月4日 星期三", _fDate).Height;
            int hInfo = TextRenderer.MeasureText("农历 九月廿六", _fInfo).Height;
            _offDate = Scale(12) + hTime + Scale(4);
            _offInfo = _offDate + hDate + Scale(2);
            _headerH = _offInfo + hInfo + Scale(6);
            _hasLocal = LocalClock.Enabled; // F2：本机时间画在头部大时间右侧（时区不同才显示）

            _pad = Scale(14); _titleH = Scale(32); _weekH = Scale(28);
            _cellH = Scale(60); _cellW = Scale(58); _footerH = Scale(40);
            _wkCol = Settings.ShowWeekNumbers ? Scale(30) : 0;
            int w = _pad * 2 + _wkCol + _cellW * 7;
            _calW = w; // 月历区宽度
            if (_cardW == 0) _cardW = Scale(236); // 详情卡片宽度（窗内常驻预留；F5 加维度后 212 放不下月相/百忌行）
            int gap = Scale(8);
            int fullW = _calW + gap + _cardW; // 窗口常驻全宽 = 月历 + 透明缝隙 + 卡片
            // 滚动视口：能同时看到当前月块与下月块的开头（月块步进见 ViewportStep()）
            _viewportH = Scale(452);
            int h = _pad + _headerH + _titleH + _viewportH + _footerH + Scale(8);

            Rectangle tray; DockEdge dock;
            TaskbarLayout.Current(out tray, out dock);
            // 目标屏幕先定下来（审查 S08）：有记忆位置就用它所在屏，否则用任务栏屏。
            // 尺寸必须按**最终目标屏**的工作区算——此前按任务栏屏算完尺寸、位置却
            // 移到另一块小屏，结果面板超出那块屏的工作区
            Screen scr;
            if (Settings.PanelX >= 0 && Settings.PanelY >= 0)
                scr = Screen.FromPoint(new Point(Settings.PanelX, Settings.PanelY));
            else
                scr = tray.IsEmpty ? Screen.PrimaryScreen : Screen.FromRectangle(tray);
            // 审查 T16/R12/S08：按目标屏幕工作区同时钳制宽高。
            // 宽度：月历本身是硬核；卡片可收缩到 200 逻辑像素，仍放不下就改为
            // **覆盖式**（卡片盖在月历上，不再并排占宽）——1280×200% 这类小屏
            // 原来 868+16+400=1284 > 可用宽，缩到下限也放不下。
            // 高度：视口可下探到 160 逻辑像素（视口可滚动），面板完整落在工作区内
            Rectangle waPre = scr.WorkingArea;
            int maxW = waPre.Width - Scale(16);
            bool cardOverlay = false;
            if (fullW > maxW)
            {
                int shrink = fullW - maxW;
                int minCard = Scale(200);
                if (_cardW - shrink >= minCard)
                {
                    _cardW -= shrink;
                    fullW = _calW + gap + _cardW;
                }
                else
                {
                    // 收缩到下限仍超宽 → 覆盖式：窗口只留月历宽度，卡片浮在其上
                    cardOverlay = true;
                    fullW = _calW;
                }
            }
            int maxH = waPre.Height - Scale(16);
            if (h > maxH)
            {
                _viewportH = Math.Max(Scale(160), _viewportH - (h - maxH));
                h = _pad + _headerH + _titleH + _viewportH + _footerH + Scale(8);
            }
            Size = new Size(fullW, h);

            // F1：窗口自创建起常驻全尺寸，月历固定占窗内一侧、卡片预留另一侧。
            // 开合只切换透明分区（Region），不改窗口位置/大小——反复 resize/移动
            // 正是此前"单击日期闪烁"的根源（卡片区域反复露底/覆盖）。
            // 关闭时卡片区不在 Region 内：不可见、鼠标点击穿透。
            _cardSide = dock == DockEdge.Left ? 1 : -1; // 卡片朝屏幕中央：左停靠→右侧，其余→左侧
            if (cardOverlay)
            {
                // 覆盖式：卡片与月历同区，打开时浮在月历之上
                _calX = 0;
                _cardRect = new Rectangle(0, 0, _calW, h);
            }
            else if (_cardSide < 0)
            {
                _calX = _cardW + gap;                          // 卡片在左：月历靠右
                _cardRect = new Rectangle(0, 0, _cardW, h);
            }
            else
            {
                _calX = 0;                                      // 卡片在右：月历靠左
                _cardRect = new Rectangle(_calW + gap, 0, _cardW, h);
            }
            Region = new Region(RoundedPath(new Rectangle(_calX, 0, _calW - 1, h - 1), Scale(10)));

            // 月历区锚到时钟所在角（窗口额外带上卡片区宽度，月历可见位置与旧版一致）
            var wa = scr.WorkingArea;
            Point loc;
            if (dock == DockEdge.Top) loc = new Point(wa.Right - fullW - Scale(10), wa.Top + Scale(8));
            else if (dock == DockEdge.Left) loc = new Point(wa.Left + Scale(10), wa.Bottom - h - Scale(8));
            else loc = new Point(wa.Right - fullW - Scale(10), wa.Bottom - h - Scale(8)); // 底/右停靠
            loc.X = Math.Max(wa.Left, Math.Min(loc.X, wa.Right - fullW));
            loc.Y = Math.Max(wa.Top, Math.Min(loc.Y, wa.Bottom - h));
            if (Settings.PanelX >= 0 && Settings.PanelY >= 0)
            {
                // 记忆位置（A8：拖动头部后保存）：钳回该位置所在屏幕的工作区，
                // 屏幕拓扑变化（拔显示器等）时自动收回可见范围。
                // 目标屏 scr 已按该记忆位置选定，尺寸也是按它的工作区算的（审查 S08）
                loc = new Point(
                    Math.Max(wa.Left, Math.Min(Settings.PanelX, wa.Right - fullW)),
                    Math.Max(wa.Top, Math.Min(Settings.PanelY, wa.Bottom - h)));
            }
            Location = loc;

            DateTime now = Now();
            _selected = now.Date;
            _viewMonth = new DateTime(now.Year, now.Month, 1);

            _tipPanel = new ToolTip { InitialDelay = 400, ReshowDelay = 300, ShowAlways = true };

            _timer.Interval = 500;
            _timer.Tick += delegate { Invalidate(); };
            _timer.Start();

            // 滚动吸附动画（仅动画期间开启，见 TickAnim）
            _anim.Interval = 16;
            _anim.Tick += delegate { TickAnim(); };
        }

        private int Scale(int v) { return (int)Math.Round(v * _s); }

        private static DateTime Now()
        {
            return MainClock.Now; // F3：跟随设置里的主时区
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80;  // WS_EX_TOOLWINDOW
                cp.ClassStyle |= 0x20000;
                return cp;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            CalendarData.ReloadOverrides();
            AgendaStore.Reload(); // 每次打开面板刷新日程/节假日配置
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                if (_cardOpen) { CloseCard(); return; }              // 先收详情卡片（F1）
                if (_pickMode != 0) { _pickMode = 0; Invalidate(); } // 再收起年月选择器，最后关面板
                else Close();
                return;
            }
            if (_pickMode == 3) return; // 列表视图无导航

            // 键盘导航（与主流日历一致）：方向键移日、PgUp/PgDn 翻页、T 回今天、Enter 开卡片
            int dx = 0, dy = 0;
            switch (e.KeyCode)
            {
                case Keys.Left: dx = -1; break;
                case Keys.Right: dx = 1; break;
                case Keys.Up: dy = -1; break;
                case Keys.Down: dy = 1; break;
                case Keys.PageUp: StepMonth(-1); return;
                case Keys.PageDown: StepMonth(1); return;
                case Keys.T: GoToday(); return;
                case Keys.Enter:
                    if (_pickMode == 0 && !_cardOpen) OpenCard(_selected);
                    return;
                default: return;
            }
            DateTime t = _selected.AddDays(dx + dy * 7);
            if (t.Year < 1901 || t.Year > 2100) return;
            _selected = t;
            if (t.Year != _viewMonth.Year || t.Month != _viewMonth.Month)
                EnsureMonthVisible(new DateTime(t.Year, t.Month, 1)); // 视口滚动跟随，不再跳页
            if (_cardOpen) _cardDay = t; // 卡片开着时跟随移动（Esc 逐级收起行为不变）
            Invalidate();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (_editOpen) return; // 日程编辑窗持有焦点时面板保持打开
            Close();
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            Point pRaw = e.Location;
            if (_cardOpen && _cardRect.Contains(pRaw)) { CardClick(pRaw); return; } // F1：卡片内点击
            Point p = pRaw; // 月历矩形全部为窗内坐标（含 _calX），命中无需再平移
            if (_btnAgenda.Contains(p)) { ToggleList(); return; } // N2：近期日程
            if (_btnToday.Contains(p)) { GoToday(); return; }
            if (_pickMode == 3)
            {
                // 列表：点条目跳转那天；点空白收起
                Rectangle a = PickArea();
                int row = (p.Y - a.Y - Scale(6)) / Scale(26);
                int idx = row + _listScroll;
                if (row >= 0 && idx >= 0 && idx < _listItems.Count &&
                    p.X >= a.X && p.X <= a.Right && a.Y + Scale(6) + row * Scale(26) + Scale(26) <= a.Bottom + Scale(26))
                {
                    DateTime d = _listItems[idx].Date;
                    _viewMonth = new DateTime(d.Year, d.Month, 1);
                    _scrollOffset = 0; // 跳转月归位视口顶块
                    _selected = d;
                    _pickMode = 0;
                }
                else _pickMode = 0;
                _hot = -1;
                Invalidate();
                return;
            }
            if (_pickMode != 0) { PickClick(p); return; }

            // 月块卡片流：先查块月标题（下钻），再查块内日格
            int k = BlockAt(p.Y);
            if (k >= 0 && _scrollOffset == 0)
            {
                int top = BlockTop(k);
                Rectangle tr = new Rectangle(_calX + _pad, top, _cellW * 7, Scale(22));
                if (tr.Contains(p))
                {
                    DrillTitle(new DateTime(_viewMonth.Year, _viewMonth.Month, 1).AddMonths(k).Year);
                    return;
                }
            }
            DateTime hit;
            if (HitDayCell(p, out hit))
            {
                HandleGridClick(hit);
            }
        }

        // 双击的第二击走 WM_LBUTTONDBLCLK → MouseDown(Clicks=2)，MouseClick 不一定触发，
        // 在此兜底汇入 HandleGridClick；与单击一样只做浏览跟随（幂等，无编辑路径）。
        // 另：头部信息区（大时间/日期/农历行）按下拖动移动面板，位置记忆到 settings.ini（A8）；
        // 标题栏（下钻）与卡片按钮不在拖动区内，点击行为不受影响。
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Point p = e.Location;
            if (e.Clicks < 2)
            {
                Rectangle dragZone = new Rectangle(_calX, 0, _calW, _pad + _headerH);
                if (_pickMode == 0 && dragZone.Contains(p))
                {
                    ReleaseCapture();
                    SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); // WM_NCLBUTTONDOWN + HTCAPTION
                    SavePanelPos(); // 拖动循环结束后落盘
                }
                return;
            }
            DateTime hit;
            if (_pickMode == 0 && HitDayCell(p, out hit))
            {
                HandleGridClick(hit);
            }
        }

        // 视口内点 → 日期（块几何反解：全局 y → 块 k → 块内标题/周头/网格区段）；非日格返回 false
        private bool HitDayCell(Point p, out DateTime d)
        {
            d = DateTime.MinValue;
            if (_pickMode != 0 || !_viewport.Contains(p.X, p.Y)) return false;
            int step = ViewportStep();
            int k = BlockAt(p.Y);
            if (k < 0) return false;
            int top = BlockTop(k);
            int inBlock = p.Y - top;
            int gridY = Scale(22) + Scale(22); // 块内：标题行 + 周头行
            if (inBlock < gridY) return false; // 月标题/周头行
            int relY = inBlock - gridY;
            int row = Math.Max(0, Math.Min(5, relY / _cellH));
            int relX = p.X - (_calX + _pad + _wkCol);
            if (relX < 0 || relX >= _cellW * 7) return false;
            int col = Math.Max(0, Math.Min(6, relX / _cellW));
            DateTime month = _viewMonth.AddMonths(k);
            if (month.Year < 1901 || month.Year > 2100) return false;
            d = GridStart(month).AddDays(row * 7 + col).Date;
            return true;
        }

        // 面板位置记忆：钳进所在屏幕工作区后写入 settings.ini
        private void SavePanelPos()
        {
            Point pt = Location;
            Screen scr = Screen.FromPoint(new Point(pt.X + Width / 2, pt.Y + Height / 2));
            Rectangle wa = scr.WorkingArea;
            Settings.PanelX = Math.Max(wa.Left, Math.Min(pt.X, wa.Right - Width));
            Settings.PanelY = Math.Max(wa.Top, Math.Min(pt.Y, wa.Bottom - Height));
            Settings.Save();
        }

        // 日格点击统一入口（含系统判定为"双击"的第二击）：全部按浏览处理——选中
        // 并让详情卡片跟随。日期格不响应双击编辑（优效日历同款交互）：连点的第一组
        // 两连击与"从容双击编辑"在系统层面不可区分，保留双击必然连点误弹编辑窗；
        // 编辑入口收敛到卡片上的"编辑日程…"按钮，任何点击节奏下都不闪编辑窗。
        private void HandleGridClick(DateTime d)
        {
            bool rapidRepeat = DateTime.Now.Subtract(_lastGridClick).TotalMilliseconds < 650
                && _lastGridClickDay == d;
            _lastGridClick = DateTime.Now;
            _lastGridClickDay = d;
            _selected = d;
            // 点击相邻月的灰显日期：视口自动滚到该日期所属月份，完整呈现那个月
            if (d.Year != _viewMonth.Year || d.Month != _viewMonth.Month)
                EnsureMonthVisible(new DateTime(d.Year, d.Month, 1));
            if (!rapidRepeat && _cardOpen && _cardDay == d) CloseCard();
            else OpenCard(d);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Point pRaw = e.Location;
            if (_cardOpen && _cardRect.Contains(pRaw)) // F1：卡片按钮悬停
            {
                int hotCard = _btnCardPrev.Contains(pRaw) ? 1 : _btnCardNext.Contains(pRaw) ? 2
                    : _btnCardClose.Contains(pRaw) ? 3 : _btnCardEdit.Contains(pRaw) ? 4 : 0;
                if (hotCard != _cardHot) { _cardHot = hotCard; Invalidate(); }
                ClearDayTip();
                Cursor = hotCard > 0 ? Cursors.Hand : Cursors.Default;
                return;
            }
            if (_cardHot != 0) { _cardHot = 0; Invalidate(); }
            int hot = HitHot(pRaw); // 月历矩形为窗内坐标（含 _calX），直接命中
            if (hot != _hot) { _hot = hot; Invalidate(); }
            DateTime hd;
            if (_pickMode == 0 && HitDayCell(pRaw, out hd))
            {
                if (hd != _hotDate) { _hotDate = hd; Invalidate(); }
                UpdateDayTip(hd);
                Cursor = AgendaStore.Has(hd) ? Cursors.Hand : Cursors.Default;
            }
            else
            {
                if (_hotDate != DateTime.MinValue) { _hotDate = DateTime.MinValue; Invalidate(); }
                ClearDayTip();
                Cursor = hot >= 0 ? Cursors.Hand : Cursors.Default;
            }
        }

        // 日格悬停提示（N4 扩展）：日期 + 角标原因（节日名）+ 当天日程
        // 仅在有日程或角标原因不是"周末"时显示，避免每个周末都冒提示
        private void UpdateDayTip(DateTime d)
        {
            if (d == _tipDay) return;
            _tipDay = d;
            CalendarData.DayInfo di = CalendarData.Get(d);
            string reason = CalendarData.BadgeReason(d, di.Badge, di.Festival);
            List<string> agenda = AgendaStore.For(d);
            if (agenda.Count == 0 && (reason == null || reason == "周末"))
            {
                _tipPanel.SetToolTip(this, "");
                return;
            }
            List<string> lines = new List<string>();
            lines.Add(d.ToString("M月d日 ") + WeekNames[((int)d.DayOfWeek + 6) % 7]);
            if (reason != null) lines.Add(reason + (di.Badge == "班" ? "（补班）" : "（休）"));
            foreach (string t in agenda) lines.Add("· " + t);
            _tipPanel.SetToolTip(this, string.Join("\n", lines.ToArray()));
        }

        private void ClearDayTip()
        {
            if (_tipDay == DateTime.MinValue) return;
            _tipDay = DateTime.MinValue;
            _tipPanel.SetToolTip(this, "");
        }

        // B4：双击某天打开日程编辑窗（--agenda-demo 测试入口也会调用）
        public void OpenAgenda(DateTime d)
        {
            if (_editor != null && !_editor.IsDisposed) { _editor.Activate(); return; }
            _editOpen = true;
            ClearDayTip();
            _editor = new AgendaEditor(this, d);
            _editor.Show();
        }

        // 由 AgendaEditor.FormClosed 回调：恢复焦点
        public void EndAgendaEdit()
        {
            _editOpen = false;
            _editor = null;
            try { Activate(); }
            catch { }
        }

        // ---- F1：日期详情卡片（优效日历式侧弹卡）----

        // 打开/刷新某天的详情卡片（--day-detail 视觉入口也会调用）。
        // 观感是月历旁弹出一张独立卡片（透明缝隙分隔）；仍是同一窗口，卡片开合
        // 只切换透明分区，月历位置纹丝不动，焦点/失焦/Esc 行为不变。
        public void OpenCard(DateTime d)
        {
            _cardDay = d;
            _selected = d;
            if (_cardOpen) { Invalidate(); return; }
            _cardOpen = true;
            ApplyCardLayout();
        }

        private void CloseCard()
        {
            if (!_cardOpen) return;
            _cardOpen = false;
            _cardHot = 0;
            ApplyCardLayout();
        }

        // 卡片开合：只切换透明分区（Region）。窗口位置/大小自创建起永不变
        // （构造器已常驻预留卡片区），反复 resize/移动造成的露底闪烁随之根除。
        // 关闭时卡片区不在 Region 内：不可见、点击穿透。
        private void ApplyCardLayout()
        {
            int h = ClientSize.Height;
            using (GraphicsPath p1 = RoundedPath(new Rectangle(_calX, 0, _calW - 1, h - 1), Scale(10)))
            using (GraphicsPath p2 = _cardOpen
                ? RoundedPath(new Rectangle(_cardRect.X, _cardRect.Y, _cardRect.Width - 1, h - 1), Scale(10))
                : null)
            {
                Region r = new Region(p1);
                if (p2 != null) r.Union(p2);
                Region old = Region;
                Region = r;
                if (old != null) old.Dispose();
            }
            Invalidate();
        }

        private void CardClick(Point p)
        {
            if (_btnCardClose.Contains(p)) { CloseCard(); return; }
            if (_btnCardPrev.Contains(p)) { StepCard(-1); return; }
            if (_btnCardNext.Contains(p)) { StepCard(1); return; }
            if (_btnCardEdit.Contains(p)) { OpenAgenda(_cardDay); return; }
            _cardHot = 0; // 点卡片空白不关闭，避免误触
            Invalidate();
        }

        // 卡片 ‹ › 逐日翻看；跨月时视口滚动跟随目标月
        private void StepCard(int dir)
        {
            DateTime t = _cardDay.AddDays(dir);
            if (t.Year < 1901 || t.Year > 2100) return;
            _cardDay = t;
            _selected = t;
            if (t.Year != _viewMonth.Year || t.Month != _viewMonth.Month)
                EnsureMonthVisible(new DateTime(t.Year, t.Month, 1));
            Invalidate();
        }

        // 假期行：当天在假期区间内 = "国庆节 第2天/共8天"；否则距下一个法定/传统节日倒计时
        private string HolidayLine(DateTime d)
        {
            Dictionary<DateTime, string> feed = HolidayFeed.Data;
            if (feed != null && feed.ContainsKey(d) && feed[d] == "休")
            {
                DateTime start = d, end = d;
                while (feed.ContainsKey(start.AddDays(-1)) && feed[start.AddDays(-1)] == "休")
                    start = start.AddDays(-1);
                while (feed.ContainsKey(end.AddDays(1)) && feed[end.AddDays(1)] == "休")
                    end = end.AddDays(1);
                int total = (int)(end - start).TotalDays + 1;
                int nth = (int)(d - start).TotalDays + 1;
                CalendarData.DayInfo si = CalendarData.Get(start);
                string name = CalendarData.BadgeReason(start, "休", si.Festival) ?? "假期";
                return name + " 第" + nth + "天 / 共" + total + "天";
            }
            DateTime hd; string hn;
            if (CalendarData.NextFestival(d, out hd, out hn))
            {
                int cd = (int)(hd - d).TotalDays;
                return cd == 0 ? "今天 " + hn : "距 " + hn + " 还有 " + cd + " 天";
            }
            return null;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hot != -1) { _hot = -1; Invalidate(); }
            if (_hotDate != DateTime.MinValue) { _hotDate = DateTime.MinValue; Invalidate(); }
            if (_cardHot != 0) { _cardHot = 0; Invalidate(); }
            ClearDayTip();
            Cursor = Cursors.Default;
        }

        // 按钮 / 选择器格子 / 列表行 的悬停命中（驱动手型光标与高亮）；日格悬停走 _hotDate（HitDayCell）
        private int HitHot(Point p)
        {
            if (_btnToday.Contains(p)) return 4;
            if (_btnAgenda.Contains(p)) return 5;
            if (_pickMode == 3)
            {
                Rectangle a = PickArea();
                int row = (p.Y - a.Y - Scale(6)) / Scale(26);
                int idx = row + _listScroll;
                if (row >= 0 && idx >= 0 && idx < _listItems.Count && p.X >= a.X && p.X <= a.Right)
                    return 200 + idx;
                return -1;
            }
            if (_pickMode == 0) return -1;
            for (int i = 0; i < 12; i++)
                if (PickCell(i).Contains(p)) return 10 + i;
            return -1;
        }

        // 滚轮：月块流按像素滚动（250ms 无操作吸附月界）；选月视图翻年；选年视图翻十年；列表滚动（下滚=向后）
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_pickMode == 3)
            {
                int rowH = Scale(26);
                int capacity = Math.Max(1, (PickArea().Height - Scale(12)) / rowH);
                _listScroll = Math.Max(0, Math.Min(Math.Max(0, _listItems.Count - capacity),
                    _listScroll + (e.Delta < 0 ? 2 : -2)));
                Invalidate();
                return;
            }
            if (_pickMode == 0)
            {
                // 像素级连续滚动（优效日历式）：不吸附，可停在任意位置；下滚看未来月。
                // 停止后视口顶块渐为「当前月」（标题强调色），滚动中顶部有月份提示浮层
                int step = ViewportStep();
                int target = _scrollOffset + (e.Delta < 0 ? step / 3 : -step / 3);
                if (target != _scrollOffset)
                {
                    BeginScroll(target);
                    NormalizeScroll();
                    _lastWheel = DateTime.Now; // 月份提示浮层显示窗口（900ms）
                    Invalidate();
                }
                return;
            }
            StepMonth(e.Delta < 0 ? 1 : -1);
        }

        // 翻页键 / 选月选年视图共用的步进：mode0 吸附式翻月（动画滚过整块），其余翻年/翻十年
        // （年月限制在农历支持范围 1901–2100 内，越界直接忽略）
        private void StepMonth(int dir)
        {
            if (_pickMode == 3) return; // 列表视图无翻页
            if (_pickMode == 0)
            {
                DateTime t = _viewMonth.AddMonths(dir);
                if (t.Year < 1901 || t.Year > 2100) return;
                EnsureMonthVisible(t);
            }
            else
            {
                int y = _pickYear + dir * (_pickMode == 2 ? 10 : 1);
                if (y < 1901 || y > 2100) return;
                _pickYear = y;
            }
            Invalidate();
        }

        // 点月块标题逐级切换：月历 → 选月 → 选年 → 返回选月
        // （Windows 自带日历 / WinUI CalendarView / v-calendar 等主流日历的通用做法：
        //   标题即当前层级名，点击上钻；从上层选中一项则下钻返回）
        private void DrillTitle(int year)
        {
            if (_pickMode == 0) { _pickMode = 1; _pickYear = year; }
            else _pickMode = _pickMode == 1 ? 2 : 1;
            _hot = -1;
            _hotDate = DateTime.MinValue;
            Invalidate();
        }

        // 底部"近期日程"按钮（N2）：在月历与列表视图间切换（--list-demo 也会调用）
        public void ToggleList()
        {
            if (_pickMode == 3) _pickMode = 0;
            else
            {
                _pickMode = 3;
                _listItems = AgendaStore.Upcoming(Now().Date, 14);
                _listScroll = 0;
            }
            _hot = -1;
            _hotDate = DateTime.MinValue;
            Invalidate();
        }

        // 年月选择器视觉/测试入口（--picker-demo）：直接进入选月视图
        public void OpenPickerDemo()
        {
            _pickMode = 1;
            _pickYear = _viewMonth.Year;
            _hot = -1;
            Invalidate();
        }

        // 点击选择器格子以外（头部/底部/缝隙）视为放弃选择，收起回月历
        private void PickClick(Point p)
        {
            for (int i = 0; i < 12; i++)
            {
                if (!PickCell(i).Contains(p)) continue;
                if (_pickMode == 1)
                {
                    _viewMonth = new DateTime(_pickYear, i + 1, 1);
                    _scrollOffset = 0; // 选定月归位视口顶块
                    _pickMode = 0;
                }
                else
                {
                    int y = DecadeStart() - 1 + i;
                    if (y < 1901 || y > 2100) return; // 农历支持范围外不响应
                    _pickYear = y; _pickMode = 1;
                }
                _hot = -1;
                Invalidate();
                return;
            }
            _pickMode = 0; _hot = -1; Invalidate();
        }

        private DateTime GridStart()
        {
            return GridStart(_viewMonth);
        }

        // 某月块的网格首格（该月 1 号回退到最近周一，周一起始）
        private static DateTime GridStart(DateTime month)
        {
            DateTime first = new DateTime(month.Year, month.Month, 1);
            return first.AddDays(-(((int)first.DayOfWeek + 6) % 7));
        }

        // ---- 多月滚动卡片流几何（优效日历式：每月一块，块间间隔，滚轮滚动+吸附） ----

        // 单块步进：月标题行 + 周头行 + 6 行网格 + 块间间隔（与 DrawBlock 的布局严格一致）
        private int ViewportStep() { return Scale(22) + Scale(22) + _cellH * 6 + Scale(12); }

        // 块 k（月份 = _viewMonth.AddMonths(k)）顶部在窗内的 y
        private int BlockTop(int k) { return _viewport.Y + k * ViewportStep() - _scrollOffset; }

        // 窗口 y → (块 k, 块内 y)；找不到（视口外）返回 k=-1
        private int BlockAt(int winY)
        {
            int step = ViewportStep();
            for (int k = -2; k <= 2; k++)
            {
                int top = BlockTop(k);
                if (winY >= top && winY < top + step - Scale(12)) return k;
            }
            return -1;
        }

        // 开始滚动（清除悬停与 tooltip：内容在动，悬停必然失准）
        private void BeginScroll(int newOffset)
        {
            if (newOffset == _scrollOffset) return;
            _scrollOffset = newOffset;
            _hotDate = DateTime.MinValue;
            _hot = -1;
            ClearDayTip();
            Invalidate();
        }

        // 16ms 动画循环：只服务 EnsureMonthVisible 的对齐动画（键盘/卡片跨月的定向滚动）。
        // 滚轮滚动不吸附——优效日历式：可停在任意位置，月份归属由 NormalizeScroll 随滚动归一
        private void TickAnim()
        {
            if (_animFrom == _animTo) { StopAnim(); return; }
            double t = (DateTime.Now - _animStart).TotalMilliseconds / 140.0;
            if (t >= 1)
            {
                _scrollOffset = _animTo;
                NormalizeScroll();
                StopAnim();
                Invalidate();
                return;
            }
            double ease = 1 - (1 - t) * (1 - t) * (1 - t); // easeOutCubic
            _scrollOffset = _animFrom + (int)Math.Round((_animTo - _animFrom) * ease);
            Invalidate();
        }

        private void StopAnim()
        {
            _anim.Stop();
            _animFrom = _animTo = 0;
        }

        // 把偏移归一到 ±半块 段内：跨过半块就把对应月并入 _viewMonth（视口中线附近的块）。
        // 滚动可停在任意位置（优效日历式，不强制吸附），_viewMonth 始终等于「当前月」
        // （月标题强调色/提示浮层/选月器/GoToday/EnsureMonthVisible 语义稳定）。
        // 用 Round 而非 Floor：滚轮步进是 step/3 整除值，3 格累计 414≠416，Floor 永远差 2px 不归一
        private void NormalizeScroll()
        {
            int step = ViewportStep();
            int n = (int)Math.Round((double)_scrollOffset / step);
            if (n == 0) return;
            DateTime t = _viewMonth.AddMonths(n);
            if (t.Year >= 1901 && t.Year <= 2100)
            {
                _viewMonth = t;
                _scrollOffset -= n * step;
            }
            else
            {
                _scrollOffset = 0; // 顶到农历支持边界（滚轮入口已钳制，正常到不了这里）
            }
        }

        // 让目标月份滚动到视口顶（键盘跨月/卡片跨月/列表跳转联动），动画滑入后归一
        private void EnsureMonthVisible(DateTime month)
        {
            NormalizeScroll(); // 先归一段内偏移，diff 才是准确的块数
            int diff = (month.Year - _viewMonth.Year) * 12 + month.Month - _viewMonth.Month;
            if (diff == 0)
            {
                if (_scrollOffset != 0) { _animFrom = _scrollOffset; _animTo = 0; _animStart = DateTime.Now; _anim.Start(); }
                return;
            }
            _animFrom = _scrollOffset;
            _animTo = diff * ViewportStep();
            _animStart = DateTime.Now;
            _anim.Start();
        }

        // ---- 年月选择视图几何（与 DrawPickCell 的绘制严格一致）----

        // 格子区 = 整个滚动视口（多月卡片流的可见范围；选择器/列表覆盖它）。
        // 窗内坐标含 _calX（详情卡片开着时月历区整体右移，F1）
        private Rectangle PickArea()
        {
            return new Rectangle(_calX + _pad + _wkCol, _viewport.Y, _cellW * 7, _viewportH);
        }

        // 12 个格子（4 列 × 3 行）：选月视图=1~12月；选年视图=十年区前一年~后一年（两端灰显）
        private Rectangle PickCell(int i)
        {
            Rectangle a = PickArea();
            int cw = a.Width / 4, ch = a.Height / 3;
            return new Rectangle(a.X + cw * (i % 4), a.Y + ch * (i / 4), cw, ch);
        }

        private int DecadeStart() { return _pickYear - _pickYear % 10; }

        private void GoToday()
        {
            DateTime n = Now().Date;
            _selected = n;
            DateTime m = new DateTime(n.Year, n.Month, 1);
            _pickMode = 0;
            StopAnim(); // 复位任何滚动状态后再对齐今天所在月
            _viewMonth = m;
            _scrollOffset = 0;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = _calW; // 月历区宽度（详情卡片开着时窗体更宽，月历坐标整体平移 _calX）

            // F1：月历与卡片各自画圆角边框，中间是透明缝隙（Region 已抠空）。
            // 注意：TextRenderer(GDI) 不吃 GDI+ 世界变换，所以月历内容一律用
            // "构造矩形时直接 + _calX" 的窗内坐标，不用 TranslateTransform。
            using (Pen pen = new Pen(P.Border))
            {
                g.DrawPath(pen, RoundedPath(new Rectangle(_calX, 0, w - 1, ClientSize.Height - 1), Scale(10)));
                if (_cardOpen)
                    g.DrawPath(pen, RoundedPath(
                        new Rectangle(_cardRect.X, _cardRect.Y, _cardRect.Width - 1, ClientSize.Height - 1), Scale(10)));
            }

            // 头部：中国时间（右侧附本机时间，F2）+ 选中日期 + 农历干支（行距按字体行高排布）
            CalendarData.DayInfo di = CalendarData.Get(_selected);
            int x = _calX + _pad, y = _pad;
            string timeText = Now().ToString("HH:mm:ss");
            TextRenderer.DrawText(g, timeText, _fTime, new Point(x, y + Scale(12)), _cText);
            if (_hasLocal)
            {
                // 本机时间贴在大时间右下角（底部基线对齐），小字弱化不抢焦点
                Size tsz = TextRenderer.MeasureText(timeText, _fTime);
                string localText = LocalClock.ShortText; // "本机 HH:mm"
                Size lsz = TextRenderer.MeasureText(localText, _fInfo);
                int lx = x + tsz.Width + Scale(10);
                int ly = y + Scale(12) + tsz.Height - lsz.Height - Scale(1);
                TextRenderer.DrawText(g, localText, _fInfo, new Point(lx, ly), _cSubLunar);
            }
            string dateLine = _selected.ToString("yyyy年M月d日 ") + WeekFull[(int)_selected.DayOfWeek]
                + (_selected == Now().Date ? "　今天" : "");
            TextRenderer.DrawText(g, dateLine, _fDate, new Point(x, y + _offDate), _cText);
            string infoLine = "农历 " + di.LunarFullText + " · " + di.GanZhiYear + di.Animal + "年 · "
                + di.GanZhiMonth + "月 · " + di.GanZhiDay + "日";
            if (_selected == Now().Date)
            {
                string hp = Almanac.HourPillar(di.GanZhiDay, Now().Hour); // 查看今天时附当前时柱
                if (hp != null) infoLine += " · " + hp + "时";
            }
            if (di.Badge != null) infoLine += "　" + di.Badge;
            TextRenderer.DrawText(g, infoLine, _fInfo, new Point(x, y + _offInfo), _cSub);

            // 中部：mode0 = 多月滚动卡片流（每月一块：月标题 + 周头 + 网格，块间间隔，
            //   滚轮滚动 + 吸附对齐月界）；mode1/2 = 年月选择视图；mode3 = 近期日程列表。
            // 选择器/列表覆盖整个视口（矩形均为窗内坐标，含 _calX）
            int vy = _pad + _headerH + _titleH;
            _viewport = new Rectangle(_calX, vy, _calW, _viewportH);
            if (_pickMode == 0)
            {
                _todayCache = Now().Date; // 帧级缓存：DrawCell 每格比今天，Now() 是时区转换
                g.SetClip(new Rectangle(_calX, vy, _calW, _viewportH + 1)); // GDI+ 元素裁剪（文字由格级判断兜底）
                int step = ViewportStep();
                for (int k = -2; k <= 2; k++)
                {
                    int top = BlockTop(k);
                    if (top + step <= vy || top >= vy + _viewportH) continue; // 块不在视口内
                    DrawBlock(g, k, top);
                }
                g.ResetClip();
                // 月份提示浮层（优效日历同款）：滚动中/刚停下时提示视口顶块月份，帮助定位
                if ((DateTime.Now - _lastWheel).TotalMilliseconds < 900 && _scrollOffset >= 0)
                {
                    string tip = _viewMonth.ToString("yyyy年M月");
                    Size tsz = TextRenderer.MeasureText(tip, _fSection);
                    int pw = tsz.Width + Scale(30), ph = Scale(32);
                    int px = _viewport.X + (_viewport.Width - pw) / 2, py = vy + Scale(10);
                    Color bg = P.Dark ? Color.FromArgb(235, 235, 235) : Color.FromArgb(72, 72, 72);
                    Color fg = P.Dark ? Color.FromArgb(38, 38, 38) : Color.White;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (SolidBrush b = new SolidBrush(bg))
                        g.FillPath(b, UiDraw.RoundedPath(new Rectangle(px, py, pw, ph), ph / 2));
                    TextRenderer.DrawText(g, tip, _fSection, new Rectangle(px, py, pw, ph), fg,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
            }
            else
            {
                DrawPicker(g);
            }

            // 底部：近期日程（N2） + 回到今天
            int fy = _viewport.Bottom + Scale(6);
            _btnAgenda = new Rectangle(_calX + _pad, fy, Scale(84), Scale(28));
            _btnToday = new Rectangle(_calX + w - _pad - Scale(80), fy, Scale(80), Scale(28));
            DrawMiniButton(g, _btnAgenda, "近期日程", _hot == 5);
            DrawMiniButton(g, _btnToday, "回到今天", _hot == 4);

            if (_cardOpen) DrawCard(g); // F1：详情卡片（窗内坐标）
        }

        // F1：日期详情卡片主体。头部已有 时间/日期/农历干支，卡片不重复，内容：
        // 大字日期、节日/节气、休班原因、假期区间/倒计时、当天日程（可编辑）、
        // 黄历（宜忌/冲煞/纳音/建星/值神）、年度进度（第几周/第几天/进度%）
        private void DrawCard(Graphics g)
        {
            DateTime d = _cardDay;
            CalendarData.DayInfo di = CalendarData.Get(d);
            int x = _cardRect.X, cw = _cardRect.Width;
            int pad = Scale(14);
            int rx = x + pad, rw = cw - pad * 2;
            int y = _cardRect.Y + pad;
            // 溢出保护：日程/宜忌折行叠加时内容可能超过卡片高度（窗体全高），
            // 裁剪到卡片矩形内，避免画到月历区/透明缝隙上
            g.SetClip(_cardRect);

            // 右上角：‹ › ×（逐日翻看 / 关闭）
            _btnCardClose = new Rectangle(x + cw - Scale(26), _cardRect.Y + Scale(4), Scale(22), Scale(22));
            _btnCardNext = new Rectangle(_btnCardClose.Left - Scale(26), _btnCardClose.Y, Scale(22), Scale(22));
            _btnCardPrev = new Rectangle(_btnCardNext.Left - Scale(26), _btnCardClose.Y, Scale(22), Scale(22));
            DrawGlyphButton(g, _btnCardPrev, "‹", _cardHot == 1);
            DrawGlyphButton(g, _btnCardNext, "›", _cardHot == 2);
            DrawGlyphButton(g, _btnCardClose, "×", _cardHot == 3);

            // 大字日期（日 + 月 + 星期）；查看今天时大数字用强调色，与其他日期区分
            // 注：雅黑 10.5pt 行高≈18.5px，旧矩形高 18/16px 会把 CJK 最底一笔裁掉（"三"变"二"），已加高矩形
            y += Scale(4);
            bool cardToday = d.Date == Now().Date;
            TextRenderer.DrawText(g, d.Day.ToString(), _fTime, new Rectangle(rx, y, Scale(52), Scale(38)),
                cardToday ? _cAccent : _cText, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, d.ToString("M月"), _fDate,
                new Rectangle(rx + Scale(58), y + Scale(3), rw - Scale(58), Scale(19)),
                _cText, TextFormatFlags.Left | TextFormatFlags.Top);
            TextRenderer.DrawText(g, WeekFull[(int)d.DayOfWeek], _fDate,
                new Rectangle(rx + Scale(58), y + Scale(23), rw - Scale(58), Scale(21)),
                _cSub, TextFormatFlags.Left | TextFormatFlags.Top);
            y += Scale(46);

            // 农历 + 生肖年 + 月相
            TextRenderer.DrawText(g, "农历 " + di.LunarFullText + " · " + di.GanZhiYear + di.Animal + "年 · " + CalendarData.MoonPhase(d), _fInfo,
                new Rectangle(rx, y, rw, Scale(16)), _cSub,
                TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            y += Scale(21);

            // 节日 / 节气
            if (di.Festival != null || di.TermName != null)
            {
                bool isFest = di.Festival != null;
                TextRenderer.DrawText(g, isFest ? di.Festival : di.TermName, _fInfo,
                    new Rectangle(rx, y, rw, Scale(16)), isFest ? _cRed : _cBlue,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                y += Scale(21);
            }

            // 应季：数九/三伏（冬夏）或七十二候物候（全年）
            string season = CalendarData.SanFu(d) ?? CalendarData.ShuJiu(d);
            string hou = CalendarData.Hou(d);
            string seasonal = season != null ? (hou != null ? season + " · " + hou : season)
                : hou != null ? "物候 · " + hou : null;
            if (seasonal != null)
            {
                TextRenderer.DrawText(g, seasonal, _fInfo,
                    new Rectangle(rx, y, rw, Scale(16)), _cBlue,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                y += Scale(21);
            }

            // 休/班原因（"周末"这类日常角标不占行）
            string reason = CalendarData.BadgeReason(d, di.Badge, di.Festival);
            if (reason != null && reason != "周末")
            {
                bool work = di.Badge == "班";
                TextRenderer.DrawText(g, reason + (work ? "（补班）" : "（休）"), _fInfo,
                    new Rectangle(rx, y, rw, Scale(16)), work ? _cWorkFg : _cRestFg,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                y += Scale(21);
            }

            // 假期区间 / 倒计时：胶囊徽章（强调色浅底），头部信息区与正文区的视觉分界
            string hol = HolidayLine(d);
            if (hol != null)
            {
                y += DrawPill(g, hol, y, rx, rw, _cAccent);
            }

            // 倒数日胶囊（最近一个未到的倒数日；仅查看今天时显示，避免污染逐日翻看）
            if (cardToday)
            {
                AgendaItem cd = AgendaStore.NextCountdown(Now().Date);
                if (cd != null)
                {
                    int n = (int)(cd.Date - Now().Date).TotalDays;
                    y += DrawPill(g, n == 0 ? "今天 " + cd.Text : "距 " + cd.Text + " 还有 " + n + " 天",
                        y, rx, rw, _cAccent);
                }
            }

            DrawSep(g, rx, y, rw);
            y += Scale(11);

            // 当天日程（最多 6 行，超出折叠）
            y += DrawSectionTitle(g, "日程", y, rx, rw);
            List<AgendaItem> items = AgendaStore.On(d);
            if (items.Count == 0)
            {
                TextRenderer.DrawText(g, "暂无日程，点下方按钮添加", _fSmall,
                    new Rectangle(rx, y, rw, Scale(15)), _cSubLunar,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                y += Scale(21);
            }
            else
            {
                int shown = 0;
                foreach (AgendaItem it in items)
                {
                    if (shown >= 6)
                    {
                        TextRenderer.DrawText(g, "… 共 " + items.Count + " 项", _fSmall,
                            new Rectangle(rx, y, rw, Scale(15)), _cSub,
                            TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                        y += Scale(20);
                        break;
                    }
                    string row = (it.Time != null ? it.Time + " " : "") + it.Text;
                    TextRenderer.DrawText(g, "· " + row, _fWeek, new Rectangle(rx, y, rw, Scale(18)),
                        _cText, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                    y += Scale(22);
                    shown++;
                }
            }
            // 添加/编辑日程：轻量"图标+文字"链接式按钮（悬停补圆角底），替代笨重的灰底块
            bool emptyAgenda = items.Count == 0;
            string btnText = emptyAgenda ? "添加日程" : "编辑日程";
            string btnGlyph = emptyAgenda ? "\uE710" : "\uE70F";   // MDL2：加号 / 铅笔
            Size btnTsz = TextRenderer.MeasureText(g, btnText, _fInfo);
            int btnH = Scale(24), glyphW = Scale(16), btnPad = Scale(7);
            _btnCardEdit = new Rectangle(rx, y, btnPad + glyphW + Scale(3) + btnTsz.Width + btnPad, btnH);
            if (_cardHot == 4) FillHover(g, _btnCardEdit);
            if (_fIcon != null)
                TextRenderer.DrawText(g, btnGlyph, _fIcon,
                    new Rectangle(rx + btnPad, y, glyphW, btnH), _cAccent,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            else
                TextRenderer.DrawText(g, "+", _fWeek,
                    new Rectangle(rx + btnPad, y, glyphW, btnH), _cAccent,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, btnText, _fInfo,
                new Rectangle(rx + btnPad + glyphW + Scale(3), y, btnTsz.Width, btnH), _cAccent,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            y += Scale(34);
            DrawSep(g, rx, y, rw);
            y += Scale(11);

            // 黄历
            y += DrawSectionTitle(g, "黄历", y, rx, rw);
            string officer = Almanac.Officer(di.GanZhiDay, di.GanZhiMonth);
            y += DrawAlmanacRow(g, "宜", PanelPalette.Blend(P.Back, P.Good, 0.12f), _cGood,
                Almanac.Yi(officer), y, rx, rw);
            y += DrawAlmanacRow(g, "忌", PanelPalette.Blend(P.Back, P.Red, 0.09f), _cRed,
                Almanac.Ji(officer), y, rx, rw);
            TextRenderer.DrawText(g, Almanac.ChongSha(di.GanZhiDay) + " · " + CalendarData.Xiu(d), _fInfo,
                new Rectangle(rx, y, rw, Scale(16)), _cSub,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            y += Scale(21);
            bool yellow;
            string zs = Almanac.ZhiShen(di.GanZhiDay, di.GanZhiMonth, out yellow);
            TextRenderer.DrawText(g, Almanac.Nayin(di.GanZhiDay) + " · " + officer + "日 · " + zs + (yellow ? "（黄道）" : "（黑道）"),
                _fInfo, new Rectangle(rx, y, rw, Scale(16)), _cSub,
                TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            y += Scale(21);
            // 吉神方位 + 彭祖百忌（F5）
            string xi = Almanac.XiShen(di.GanZhiDay), cai = Almanac.CaiShen(di.GanZhiDay), pz = Almanac.PengZu(di.GanZhiDay);
            if (xi != null && cai != null)
            {
                TextRenderer.DrawText(g, "喜神 " + xi + " · 财神 " + cai, _fInfo,
                    new Rectangle(rx, y, rw, Scale(16)), _cSub,
                    TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
                y += Scale(21);
            }
            if (pz != null)
            {
                TextRenderer.DrawText(g, "百忌 " + pz, _fInfo,
                    new Rectangle(rx, y, rw, Scale(16)), _cSubLunar,
                    TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
                y += Scale(21);
            }

            // 每日一言（古典名句，按日期轮换；长句折两行）
            string quote = CalendarData.DailyQuote(d);
            if (quote != null)
            {
                bool qWrap = TextRenderer.MeasureText(g, quote, _fInfo).Width > rw;
                TextRenderer.DrawText(g, quote, _fInfo,
                    new Rectangle(rx, y, rw, qWrap ? Scale(34) : Scale(16)), _cSubLunar,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
                y += qWrap ? Scale(38) : Scale(21);
            }
            DrawSep(g, rx, y, rw);
            y += Scale(11);

            // 底部进度区：内嵌浅色圆角底，把年度/今日两条进度聚合成独立信息区
            // （溢出保护：内容极端拥挤时宁可整块不画，也不画出卡片下沿）
            if (y > ClientSize.Height - Scale(96)) return;
            Rectangle foot = new Rectangle(rx - Scale(7), y - Scale(6), rw + Scale(14), cardToday ? Scale(78) : Scale(40));
            using (SolidBrush b = new SolidBrush(PanelPalette.Blend(P.Back, P.Text, 0.05f)))
                g.FillPath(b, RoundedPath(foot, Scale(8)));
            y += Scale(5);

            // 年度进度（左：周/天，右：百分比，下：细进度条——优效日历同款信息，避免长文案被省略号截断）
            int daysInYear = DateTime.IsLeapYear(d.Year) ? 366 : 365;
            int pct = (int)Math.Round(d.DayOfYear * 100.0 / daysInYear);
            TextRenderer.DrawText(g, "第" + CalendarData.IsoWeek(d) + "周 · 第" + d.DayOfYear + "天", _fSmall,
                new Rectangle(rx, y, rw - Scale(84), Scale(15)), _cSubLunar,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, "年进度 " + pct + "%", _fSmall,
                new Rectangle(rx + rw - Scale(84), y, Scale(84), Scale(15)), _cAccent,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            y += Scale(19);
            Rectangle track = new Rectangle(rx, y, rw, Scale(4));
            using (SolidBrush tb = new SolidBrush(_cBorder))
                g.FillPath(tb, RoundedPath(track, Scale(2)));
            int fillW = Math.Max(Scale(4), (int)Math.Round(rw * (double)pct / 100.0));
            Rectangle fillR = new Rectangle(rx, y, fillW, Scale(4));
            using (SolidBrush fb = new SolidBrush(_cAccent))
                g.FillPath(fb, RoundedPath(fillR, Scale(2)));

            // 今日时间进度（仅查看今天时显示）：已过/剩余 HH:mm + 细进度条（蓝色区分年度条）
            if (d.Date == Now().Date)
            {
                y += Scale(14);
                TimeSpan gone = Now() - d.Date;
                double frac = Math.Max(0.0, Math.Min(1.0, gone.TotalDays));
                TimeSpan left = TimeSpan.FromDays(1) - gone;
                if (left < TimeSpan.Zero) left = TimeSpan.Zero;
                TextRenderer.DrawText(g, "今日已过 " + gone.ToString(@"hh\:mm"), _fSmall,
                    new Rectangle(rx, y, rw - Scale(84), Scale(15)), _cSubLunar,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(g, "剩余 " + left.ToString(@"hh\:mm"), _fSmall,
                    new Rectangle(rx + rw - Scale(84), y, Scale(84), Scale(15)), _cBlue,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                y += Scale(19);
                Rectangle dtrack = new Rectangle(rx, y, rw, Scale(4));
                using (SolidBrush tb = new SolidBrush(_cBorder))
                    g.FillPath(tb, RoundedPath(dtrack, Scale(2)));
                int dfillW = Math.Max(Scale(4), (int)Math.Round(rw * frac));
                Rectangle dfillR = new Rectangle(rx, y, dfillW, Scale(4));
                using (SolidBrush fb = new SolidBrush(_cBlue))
                    g.FillPath(fb, RoundedPath(dfillR, Scale(2)));
            }
            g.ResetClip();
        }

        // 卡片小图标字体：优先 Win11 的 Segoe Fluent Icons，回退 Win10 的 Segoe MDL2 Assets；都没有返回 null（画"+"代替）
        private static Font MakeIconFont(float pt)
        {
            foreach (string name in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
            {
                try { return new Font(new FontFamily(name), pt); }
                catch { }
            }
            return null;
        }

        // 黄历宜/忌行：彩色小标签（chip）+ 中性色条目；条目放不下自动折两行带省略号，返回实际占用高度
        private int DrawAlmanacRow(Graphics g, string label, Color chipBg, Color chipFg, string items, int y, int rx, int rw)
        {
            int chipW = Scale(18), chipH = Scale(15), gap = Scale(7);
            int itemsX = rx + chipW + gap;
            int itemsW = rw - chipW - gap;
            bool wrap = TextRenderer.MeasureText(g, items, _fInfo).Width > itemsW;
            Rectangle chip = new Rectangle(rx, y + Scale(1), chipW, chipH);
            using (SolidBrush b = new SolidBrush(chipBg))
                g.FillPath(b, RoundedPath(chip, Scale(4)));
            TextRenderer.DrawText(g, label, _fSection, chip, chipFg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            if (!wrap)
            {
                TextRenderer.DrawText(g, items, _fInfo, new Rectangle(itemsX, y, itemsW, Scale(17)), _cText,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                return Scale(21);
            }
            TextRenderer.DrawText(g, items, _fInfo, new Rectangle(itemsX, y, itemsW, Scale(36)), _cText,
                TextFormatFlags.Left | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
            return Scale(38);
        }

        // 小节标题：强调色竖条 + 粗体标题 + 右侧延伸细线（信息区视觉锚点），返回行高
        private int DrawSectionTitle(Graphics g, string text, int y, int rx, int rw)
        {
            Rectangle tick = new Rectangle(rx, y + Scale(3), Scale(3), Scale(11));
            using (SolidBrush b = new SolidBrush(_cAccent))
                g.FillPath(b, RoundedPath(tick, Scale(1)));
            Size ts = TextRenderer.MeasureText(g, text, _fSection);
            TextRenderer.DrawText(g, text, _fSection, new Rectangle(rx + Scale(9), y, ts.Width + Scale(4), Scale(17)), _cText,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            int lineX = rx + Scale(9) + ts.Width + Scale(9);
            if (lineX < rx + rw - Scale(2))
                using (Pen p = new Pen(_cBorder))
                    g.DrawLine(p, lineX, y + Scale(8), rx + rw, y + Scale(8));
            return Scale(22);
        }

        private void DrawSep(Graphics g, int x, int y, int w)
        {
            using (Pen p = new Pen(_cBorder))
                g.DrawLine(p, x, y + Scale(3), x + w, y + Scale(3));
        }

        // 胶囊徽章（强调色浅底）：假期区间/倒数日共用，返回占用高度（26 或 0=画不下）
        private int DrawPill(Graphics g, string text, int y, int rx, int rw, Color fg)
        {
            if (text == null) return 0;
            Size hz = TextRenderer.MeasureText(g, text, _fInfo);
            if (hz.Width > rw) return 0; // 超宽不画（防挤压/溢出）
            Rectangle pill = new Rectangle(rx, y + Scale(1), hz.Width + Scale(16), Scale(19));
            using (SolidBrush b = new SolidBrush(_cSelBg))
                g.FillPath(b, RoundedPath(pill, pill.Height / 2 - 1));
            TextRenderer.DrawText(g, text, _fInfo, pill, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            return Scale(26);
        }

        // 年月选择视图：选月=当年 12 个月；选年=十年区 12 年（层级名在顶部标题栏）
        private void DrawPicker(Graphics g)
        {
            if (_pickMode == 3) { DrawAgendaList(g); return; } // N2：近期日程列表
            for (int i = 0; i < 12; i++) DrawPickCell(g, i);
        }

        // N2：近期日程列表（未来 14 天，滚轮滚动，点条目跳转当天）
        private void DrawAgendaList(Graphics g)
        {
            Rectangle a = PickArea();
            int rowH = Scale(26);
            int top = a.Y + Scale(6);
            if (_listItems.Count == 0)
            {
                Rectangle all = new Rectangle(a.X, a.Y, a.Width, a.Height);
                TextRenderer.DrawText(g, "未来 14 天没有日程", _fWeek, all, _cSub,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            g.SetClip(a);
            int skip = _listScroll;
            for (int i = skip; i < _listItems.Count; i++)
            {
                int row = i - skip;
                int y = top + row * rowH;
                if (y + rowH > a.Bottom) break;
                AgendaItem it = _listItems[i];
                Rectangle rr = new Rectangle(a.X + Scale(6), y, a.Width - Scale(12), rowH);
                if (_hot == 200 + i)
                    using (SolidBrush b = new SolidBrush(_cHover))
                        g.FillPath(b, RoundedPath(rr, Scale(4)));
                bool today = it.Date == Now().Date;
                string chip = today ? "今天" : it.Date == Now().Date.AddDays(1) ? "明天"
                    : it.Date.ToString("M/d ") + WeekNames[((int)it.Date.DayOfWeek + 6) % 7];
                TextRenderer.DrawText(g, chip, _fSmall,
                    new Rectangle(rr.X, rr.Y, Scale(64), rowH),
                    it.Countdown ? _cAccent : (today ? _cAccent : _cSub),
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                string rowText = (it.Time != null ? it.Time + " " : "") + it.Text; // 带上日程自带时间
                TextRenderer.DrawText(g, rowText, _fWeek,
                    new Rectangle(rr.X + Scale(72), rr.Y, rr.Width - Scale(72), rowH),
                    it.Countdown ? _cAccent : _cText,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
            g.ResetClip();
        }

        private void DrawPickCell(Graphics g, int i)
        {
            Rectangle r = PickCell(i);
            string text; bool view, now, dim = false;
            if (_pickMode == 1)
            {
                text = (i + 1) + "月";
                view = _viewMonth.Year == _pickYear && _viewMonth.Month == i + 1;
                now = Now().Year == _pickYear && Now().Month == i + 1;
            }
            else
            {
                int y = DecadeStart() - 1 + i;
                text = y.ToString();
                dim = i == 0 || i == 11;
                view = _viewMonth.Year == y;
                now = Now().Year == y;
            }
            if (view) // 当前查看的月/年：强调色浅底圆角
                using (SolidBrush b = new SolidBrush(_cSelBg))
                    g.FillPath(b, RoundedPath(r, Scale(8)));
            else if (_hot == 10 + i)
                FillHover(g, r);
            Color c = dim ? _cDim : now ? _cAccent : _cText;
            TextRenderer.DrawText(g, text, _fWeek, r, c,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        // 悬停高亮底（圆角矩形）
        private void FillHover(Graphics g, Rectangle r)
        {
            using (SolidBrush b = new SolidBrush(_cHover))
                g.FillPath(b, RoundedPath(r, Scale(6)));
        }

        // 标题栏翻页按钮：平时仅 ‹ › 字形，悬停补圆角底（与主流日历一致）
        private void DrawGlyphButton(Graphics g, Rectangle r, string glyph, bool hot)
        {
            if (hot) FillHover(g, r);
            TextRenderer.DrawText(g, glyph, _fWeek, r, _cText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        // 月块绘制（多月滚动卡片流）：月标题（点击下钻选月）+ 周数列表头 + 周数列 + 6×7 网格。
        // top 为该块顶部的窗内 y（已含滚动偏移）；块月 = _viewMonth.AddMonths(k)。
        // 注意：TextRenderer(GDI) 不吃 GDI+ SetClip，滚动中的裁剪靠逐行/逐格与视口相交判断
        private void DrawBlock(Graphics g, int k, int top)
        {
            DateTime month = _viewMonth.AddMonths(k);
            if (month.Year < 1901 || month.Year > 2100) return;
            int bx = _calX + _pad;
            int bw = _cellW * 7;
            Rectangle vp = new Rectangle(_calX, _viewport.Y, _calW, _viewportH);

            // 月标题（优效日历式每块自带）：左对齐，点击下钻选月；查看月（吸附顶块）强调色
            Rectangle tr = new Rectangle(bx, top, bw, Scale(22));
            if (tr.Top >= vp.Top && tr.Bottom <= vp.Bottom) // 行级可见性（滚动裁剪）
            {
                bool isViewMonth = month.Year == _viewMonth.Year && month.Month == _viewMonth.Month;
                TextRenderer.DrawText(g, month.ToString("yyyy年M月"), _fSection, tr,
                    isViewMonth ? _cAccent : _cSub,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }

            // 周头行（周一起始）
            int headY = top + Scale(22);
            Rectangle headRow = new Rectangle(bx, headY, bw, Scale(22));
            if (headRow.Top >= vp.Top && headRow.Bottom <= vp.Bottom)
            {
                for (int i = 0; i < 7; i++)
                {
                    Rectangle r = new Rectangle(bx + _wkCol + _cellW * i, headY, _cellW, Scale(22));
                    TextRenderer.DrawText(g, WeekNames[i], _fWeek, r, i >= 5 ? _cRed : _cSub,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
                if (_wkCol > 0)
                    TextRenderer.DrawText(g, "周", _fSmall, new Rectangle(bx, headY, _wkCol - Scale(6), Scale(22)), _cSub,
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            }

            // 周数列（B2）：每行取该行周四的 ISO 周数
            DateTime gridStart = GridStart(month);
            int gridY = headY + Scale(22);
            if (_wkCol > 0)
            {
                for (int row = 0; row < 6; row++)
                {
                    Rectangle rc = new Rectangle(bx, gridY + _cellH * row, _wkCol - Scale(6), _cellH);
                    if (rc.Top < vp.Top || rc.Bottom > vp.Bottom) continue; // 行级可见性
                    TextRenderer.DrawText(g, CalendarData.IsoWeek(gridStart.AddDays(row * 7 + 3)).ToString(),
                        _fSmall, rc, _cSub,
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                }
            }

            // 6×7 网格（块月判定：与本块年月不同的日期灰显——修复跨月串位）
            for (int i = 0; i < 42; i++)
            {
                int col = i % 7, row = i / 7;
                Rectangle cr = new Rectangle(bx + _wkCol + _cellW * col, gridY + _cellH * row, _cellW, _cellH);
                if (cr.Bottom <= vp.Top || cr.Top >= vp.Bottom) continue; // 格级可见性（滚动裁剪）
                DrawCell(g, bx + _wkCol, gridY, col, row, gridStart.AddDays(i), month);
            }
        }

        private void DrawCell(Graphics g, int gx, int gy, int col, int row, DateTime d, DateTime blockMonth)
        {
            Rectangle r = new Rectangle(gx + _cellW * col, gy + _cellH * row, _cellW, _cellH);
            bool other = d.Year != blockMonth.Year || d.Month != blockMonth.Month;
            CalendarData.DayInfo di = CalendarData.Get(d);
            bool weekend = d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday;
            bool badge = !other && di.Badge != null;

            // 悬停高亮（按日期比对：滚动后旧 _hot 编码会错位）
            if (!other && _hotDate == d && d != _selected)
                FillHover(g, r);

            // 选中日：圆角底（与卡片/按钮的圆角语言一致，替代直角矩形）
            if (d == _selected)
                using (SolidBrush b = new SolidBrush(_cSelBg))
                    g.FillPath(b, RoundedPath(r, Scale(6)));

            bool workBadge = di.Badge == "班"; // 调休补班的周末按工作日着色
            Color numColor = other ? _cDim : (workBadge ? _cText : (di.StatutoryRest || weekend ? _cRed : _cText));

            Rectangle numRect = new Rectangle(r.X, r.Y + Scale(6), r.Width, Scale(22));
            if (d == _todayCache)
            {
                int dsz = Scale(24);
                Rectangle c = new Rectangle(r.X + (r.Width - dsz) / 2, r.Y + Scale(4), dsz, dsz);
                using (SolidBrush b = new SolidBrush(_cAccent)) g.FillEllipse(b, c);
                DrawInkCentered(g, d.Day.ToString(), _fDay, c, Color.White);
            }
            else
            {
                TextRenderer.DrawText(g, d.Day.ToString(), _fDay, numRect, numColor, TextFormatFlags.HorizontalCenter);
            }

            // 副信息两行：农历常显（此前节日/节气当天农历被整体顶掉），节日/节气着色第二行；
            // 非本月仍单行灰显。角标占右上时节日行缩短，避免文字压进角标
            if (other)
            {
                Rectangle subOther = new Rectangle(r.X, r.Y + Scale(30), r.Width, Scale(16));
                TextRenderer.DrawText(g, di.LunarText, _fSmall, subOther, _cDimSub,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
            }
            else
            {
                Rectangle sub1 = new Rectangle(r.X, r.Y + Scale(29), r.Width, Scale(15));
                TextRenderer.DrawText(g, di.LunarText, _fSmall, sub1, _cSubLunar,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
                string fest = di.Festival ?? di.TermName;
                if (fest != null)
                {
                    Rectangle sub2 = new Rectangle(r.X, r.Y + Scale(43), r.Width - (badge ? Scale(20) : 0), Scale(15));
                    TextRenderer.DrawText(g, fest, _fSmall, sub2, di.Festival != null ? _cRed : _cBlue,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
                }
            }

            if (badge)
            {
                bool work = di.Badge == "班";
                Color bg = work ? _cWorkBg : _cRestBg;
                Color fg = work ? _cWorkFg : _cRestFg;
                Rectangle br = new Rectangle(r.Right - Scale(19), r.Y + Scale(2), Scale(17), Scale(15));
                using (SolidBrush b = new SolidBrush(bg)) g.FillPath(b, RoundedPath(br, Scale(4)));
                TextRenderer.DrawText(g, di.Badge, _fSmall, br, fg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            // B4：有日程的日子画圆点（左上角，避让节日小字行）
            if (!other && AgendaStore.Has(d))
            {
                int dsz = Scale(5);
                using (SolidBrush b = new SolidBrush(_cDot))
                    g.FillEllipse(b, r.X + Scale(6), r.Y + Scale(8), dsz, dsz);
            }
        }

        // 按字形墨水边界精确居中绘制（GDI TextRenderer 的 VerticalCenter/HorizontalCenter
        // 依据整行度量，单个数字会向左上偏 1~3px；这里用 GDI+ 实测墨水宽高后定位）
        private void DrawInkCentered(Graphics g, string s, Font f, Rectangle rect, Color color)
        {
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
            {
                SizeF sz = g.MeasureString(s, f, rect.Size, sf);
                float x = rect.X + (rect.Width - sz.Width) / 2f;
                float y = rect.Y + (rect.Height - sz.Height) / 2f;
                using (SolidBrush b = new SolidBrush(color))
                    g.DrawString(s, f, b, x, y, sf);
            }
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.SystemDefault;
        }

        private void DrawMiniButton(Graphics g, Rectangle r, string text, bool hot)
        {
            using (SolidBrush b = new SolidBrush(hot ? _cBtnHot : _cBtnBg))
                g.FillPath(b, RoundedPath(r, Scale(6)));
            TextRenderer.DrawText(g, text, _fFoot, r, _cText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        private static GraphicsPath RoundedPath(Rectangle r, int rad)
        {
            return UiDraw.RoundedPath(r, rad); // 公共实现（UiDraw）
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Stop();
            _timer.Dispose();
            _anim.Stop();
            _anim.Dispose();
            _tipPanel.Dispose();
            if (_editor != null && !_editor.IsDisposed) _editor.Dispose();
            foreach (Font f in new[] { _fTime, _fDate, _fInfo, _fWeek, _fDay, _fSmall, _fFoot, _fIcon, _fSection })
                if (f != null) f.Dispose();
            base.OnFormClosed(e);
        }
    }

    // ============================ 圆角按钮 ============================

    // 自绘圆角按钮：Primary=强调色实底白字；Neutral=中性底+边框。悬停加深。
    internal sealed class RoundButton : Control
    {
        public bool Primary;
        public Color Accent, TextC, NeutralBg, NeutralBorder;

        public RoundButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            TabStop = false;
        }

        private bool _hot, _pressed;
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hot = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hot = false; _pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); _pressed = true; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }

        private static GraphicsPath Rounded(Rectangle r, int rad)
        {
            return UiDraw.RoundedPath(r, rad); // 公共实现（UiDraw）
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath p = Rounded(r, 6))
            {
                if (Primary)
                {
                    // kimi 规范：悬停加深 8%，按下加深 16%
                    Color fill = _pressed ? PanelPalette.Blend(Accent, Color.Black, 0.16f)
                        : _hot ? PanelPalette.Blend(Accent, Color.Black, 0.08f) : Accent;
                    using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
                }
                else
                {
                    using (SolidBrush b = new SolidBrush(_hot ? PanelPalette.Blend(NeutralBg, Color.Black, 0.08f) : NeutralBg))
                        g.FillPath(b, p);
                    using (Pen pen = new Pen(_hot ? PanelPalette.Blend(NeutralBorder, Color.Black, 0.12f) : NeutralBorder))
                        g.DrawPath(pen, p);
                }
            }
            TextRenderer.DrawText(g, Text, Font, r, TextC,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    // ============================ 日程编辑窗 ============================

    // 无边框圆角小窗，深浅色跟随面板；视觉规范来自 kimi-cli 讨论：
    // 窗体 344×264 圆角10；标题栏 48（标题 + 32×32 字形关闭钮）；
    // 编辑容器 312×144（底 #FAFAFA/#282828 圆角6，无边框 TextBox 内嵌，空内容显示占位）；
    // 底部 [取消 72×32 次按钮] [保存 80×32 主按钮=强调色]；Esc=取消、Ctrl+Enter=保存、Enter=换行
    internal sealed class AgendaEditor : Form
    {
        private readonly DateTime _day;
        private readonly CalendarPanel _owner;
        private readonly TextBox _box;
        private readonly Label _placeholder;
        private readonly PanelPalette P;
        private readonly Color _subC, _phC, _closeHotBg;
        private readonly Font _fTitle, _fClose, _fBtn;
        private bool _closeHot;
        private Rectangle _closeRect;
        // 打开时用户看到的当天可编辑条目（规范行）——保存时只删除这份基线里
        // "用户改完不要了"的行，窗口打开期间的外部新增不会被误删（审查 S01）
        private readonly HashSet<string> _baseline;

        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        public AgendaEditor(CalendarPanel owner, DateTime day)
        {
            _owner = owner;
            _day = day.Date;
            _baseline = AgendaStore.EditableBaseline(_day); // 审查 S01：保存时的三方合并基线
            P = PanelPalette.Load();
            Icon = AppIcon.Shared;          // Alt-Tab 处显示品牌图标
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = P.Back;
            ClientSize = new Size(344, 264);
            using (GraphicsPath p = RoundedPath(new Rectangle(0, 0, 343, 263), 10))
                Region = new Region(p);

            // 深浅两套补充色（kimi 规范值）
            Color boxBg = P.Dark ? Color.FromArgb(40, 40, 40) : Color.FromArgb(250, 250, 250);
            Color boxBorder = P.Dark ? Color.FromArgb(72, 72, 72) : Color.FromArgb(216, 216, 216);
            _subC = P.Dark ? Color.FromArgb(168, 168, 168) : Color.FromArgb(107, 107, 107);
            _phC = P.Dark ? Color.FromArgb(133, 133, 133) : Color.FromArgb(154, 154, 154);
            _closeHotBg = P.Dark ? Color.FromArgb(56, 56, 56) : Color.FromArgb(228, 231, 236);
            _fTitle = new Font("Microsoft YaHei UI", 10.5F);
            _fClose = new Font("Segoe UI", 12F);
            _fBtn = new Font("Microsoft YaHei UI", 9F);

            // 编辑容器
            Panel box = new Panel();
            box.Location = new Point(16, 52);
            box.Size = new Size(312, 144);
            box.Paint += delegate(object s, PaintEventArgs e2)
            {
                Graphics g = e2.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Rectangle rb = new Rectangle(0, 0, box.Width - 1, box.Height - 1);
                using (GraphicsPath p = RoundedPath(rb, 6))
                {
                    using (SolidBrush b = new SolidBrush(boxBg)) g.FillPath(b, p);
                    using (Pen pen = new Pen(boxBorder)) g.DrawPath(pen, p);
                }
            };
            Controls.Add(box);

            _box = new TextBox();
            _box.BorderStyle = BorderStyle.None;
            _box.Multiline = true;
            _box.ScrollBars = ScrollBars.Vertical;
            _box.Font = new Font("Microsoft YaHei UI", 10F);
            _box.BackColor = boxBg;
            _box.ForeColor = P.Text;
            _box.Location = new Point(12, 10);
            _box.Size = new Size(288, 124);
            _box.Text = string.Join("\r\n", AgendaStore.ForEditable(_day).ToArray());
            box.Controls.Add(_box);

            // 占位提示：空内容时显示，输入即消失；点击占位聚焦输入框
            _placeholder = new Label();
            _placeholder.Text = "输入日程内容…";
            _placeholder.Font = new Font("Microsoft YaHei UI", 9F);
            _placeholder.ForeColor = _phC;
            _placeholder.BackColor = boxBg;
            _placeholder.AutoSize = false;
            _placeholder.Size = new Size(200, 24);
            _placeholder.Location = new Point(13, 11);
            _placeholder.Cursor = Cursors.IBeam;
            _placeholder.Visible = _box.Text.Length == 0;
            _placeholder.MouseDown += delegate { _box.Focus(); };
            box.Controls.Add(_placeholder);
            _box.TextChanged += delegate { _placeholder.Visible = _box.Text.Length == 0; };

            // 审查 T07：每年/农历重复条目不再预填进编辑框（保存会复制成一次性副本），
            // 只读提示指引到日程管理修改
            List<string> recur = AgendaStore.ForRecurring(_day);
            if (recur.Count > 0)
            {
                Label recurTip = new Label();
                recurTip.AutoSize = false;
                recurTip.Size = new Size(312, 17);
                recurTip.Location = new Point(16, 199);
                recurTip.Font = new Font("Microsoft YaHei UI", 8F);
                recurTip.ForeColor = _subC;
                recurTip.BackColor = P.Back;
                recurTip.AutoEllipsis = true;
                recurTip.Text = "当天还有 " + recur.Count + " 条重复日程（如 " + recur[0] + "）——请在 设置 → 日程管理 中修改";
                Controls.Add(recurTip);
            }

            // 底部按钮：保存（主）+ 取消（次）
            RoundButton btnCancel = new RoundButton();
            btnCancel.Text = "取消";
            btnCancel.Font = _fBtn;
            btnCancel.Size = new Size(72, 32);
            btnCancel.Location = new Point(168, 216);
            btnCancel.Primary = false;
            btnCancel.NeutralBg = P.Back;
            btnCancel.NeutralBorder = boxBorder;
            btnCancel.TextC = _subC;
            btnCancel.Accent = P.Accent;
            btnCancel.Click += delegate { Close(); };
            Controls.Add(btnCancel);

            RoundButton btnSave = new RoundButton();
            btnSave.Text = "保存";
            btnSave.Font = _fBtn;
            btnSave.Size = new Size(80, 32);
            btnSave.Location = new Point(248, 216);
            btnSave.Primary = true;
            btnSave.Accent = P.Accent;
            btnSave.TextC = Color.White;
            btnSave.Click += delegate { Save(); };
            Controls.Add(btnSave);

            _closeRect = new Rectangle(ClientSize.Width - 16 - 32, 8, 32, 32);

            // 定位在面板上方、右对齐；越界夹回工作区
            var wa = Screen.FromControl(owner).WorkingArea;
            Point tl = owner.PointToScreen(Point.Empty);
            int x = tl.X + owner.ClientSize.Width - Width - 12;
            int y = tl.Y - Height - 10;
            Location = new Point(
                Math.Max(wa.Left + 4, Math.Min(x, wa.Right - Width - 4)),
                Math.Max(wa.Top + 4, Math.Min(y, wa.Bottom - Height - 4)));

            Shown += delegate
            {
                _box.Focus();
                _box.SelectionStart = _box.TextLength; // 光标落末尾，避免预填内容呈全选蓝底
            };
            FormClosed += delegate { _owner.EndAgendaEdit(); };
        }

        private static GraphicsPath RoundedPath(Rectangle r, int rad)
        {
            return UiDraw.RoundedPath(r, rad); // 公共实现（UiDraw）
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = RoundedPath(new Rectangle(0, 0, ClientSize.Width - 1, ClientSize.Height - 1), 10))
            using (Pen pen = new Pen(P.Border))
                g.DrawPath(pen, p);
            // 标题（48px 标题栏，左 16 垂直居中）
            TextRenderer.DrawText(g, _day.ToString("M月d日") + " 日程备忘", _fTitle,
                new Rectangle(16, 0, 240, 48), P.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            // 关闭按钮：轻量字形 ×，悬停补圆角底（不用系统红）
            if (_closeHot)
                using (SolidBrush b = new SolidBrush(_closeHotBg))
                    g.FillPath(b, RoundedPath(_closeRect, 6));
            TextRenderer.DrawText(g, "×", _fClose, _closeRect, _closeHot ? P.Text : _subC,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool hot = _closeRect.Contains(e.Location);
            if (hot != _closeHot) { _closeHot = hot; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_closeHot) { _closeHot = false; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (_closeRect.Contains(e.Location)) { Close(); return; }
            if (e.Y < 48)
            {
                // 标题栏拖动
                ReleaseCapture();
                SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Close(); return true; }
            if (keyData == (Keys.Control | Keys.Enter)) { Save(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void Save()
        {
            List<string> items = new List<string>();
            foreach (string raw in _box.Lines)
            {
                string t = raw.Trim();
                if (t.Length > 0) items.Add(t);
            }
            // 读取/写盘失败时拒绝覆盖（审查 T02）：保留窗口让用户复制内容，文件未被改动
            if (!AgendaStore.Set(_day, items, _baseline))
            {
                MessageBox.Show("保存失败：日程文件读取或写入异常（" + (AgendaStore.LoadError ?? "IO 错误")
                    + "）。原文件未改动，请稍后重试或直接编辑 agenda.txt。", "日程备忘");
                return;
            }
            FeishuSync.PushSoon(); // 编辑后立即推送飞书（未启用时为空操作）
            _owner.Invalidate();
            Close();
        }
    }

    // ============================ 飞书同步 ============================

    // 多端同步（B10）：日程 agenda.txt ↔ 飞书多维表格，手机/其他电脑经飞书 App
    // 直接编辑同一张表即可互通。
    // 隐私原则：数据只写入用户自己租户的云文档，不经过任何第三方服务器；
    // 用户在开发者后台创建"企业自建应用"（开启机器人能力），凭据只存本机
    // （App Secret 经 DPAPI 按当前用户加密），应用身份即可完成全部操作，无 OAuth。
    // 同步模型：本地行集合 / 远端「日程」列记录集合 / 上次两端共同快照，
    // 三方按行文本做集合合并——原始行文本即唯一身份，六种日程格式（含农历）
    // 无损往返；两端同时改同一条文本行时两个新行都保留（宁多勿丢）。

    // 极简 JSON 解析/编码（RFC 8259 常用子集）：对象→Dictionary<string,object>、
    // 数组→List<object>、字符串→string、数字→double、布尔、null。
    // 纯函数（--selftest 覆盖转义/嵌套/非法输入）。手写而不引 System.Web.Extensions：
    // 保持"零新增引用、单条 csc 命令"的构建约定
    internal static class Json
    {
        public static object Parse(string s)
        {
            if (s == null) return null;
            try
            {
                int i = 0;
                object v = Value(s, ref i);
                Ws(s, ref i);
                return i == s.Length ? v : null; // 尾部有剩余内容 → 非法
            }
            catch { return null; }
        }

        public static Dictionary<string, object> Obj(object o) { return o as Dictionary<string, object>; }
        public static List<object> Arr(object o) { return o as List<object>; }
        public static object Val(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            return d.TryGetValue(key, out v) ? v : null;
        }
        public static string Str(Dictionary<string, object> d, string key) { return Val(d, key) as string; }
        public static double Num(Dictionary<string, object> d, string key, double fallback)
        {
            object v = Val(d, key);
            return v is double ? (double)v : fallback;
        }

        private static void Ws(string s, ref int i)
        {
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++;
        }

        private static object Value(string s, ref int i)
        {
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException("eof");
            char c = s[i];
            if (c == '{') return ObjVal(s, ref i);
            if (c == '[') return ArrVal(s, ref i);
            if (c == '"') return StrVal(s, ref i);
            if (Match(s, ref i, "true")) return true;
            if (Match(s, ref i, "false")) return false;
            if (Match(s, ref i, "null")) return null;
            return NumVal(s, ref i);
        }

        private static bool Match(string s, ref int i, string lit)
        {
            if (i + lit.Length <= s.Length && s.Substring(i, lit.Length) == lit) { i += lit.Length; return true; }
            return false;
        }

        private static object ObjVal(string s, ref int i)
        {
            var d = new Dictionary<string, object>();
            i++;
            Ws(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return d; }
            while (true)
            {
                Ws(s, ref i);
                if (i >= s.Length || s[i] != '"') throw new FormatException("key");
                string k = StrVal(s, ref i);
                Ws(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new FormatException("colon");
                i++;
                d[k] = Value(s, ref i);
                Ws(s, ref i);
                if (i >= s.Length) throw new FormatException("obj-eof");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == '}') { i++; return d; }
                throw new FormatException("obj-sep");
            }
        }

        private static object ArrVal(string s, ref int i)
        {
            var list = new List<object>();
            i++;
            Ws(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return list; }
            while (true)
            {
                list.Add(Value(s, ref i));
                Ws(s, ref i);
                if (i >= s.Length) throw new FormatException("arr-eof");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == ']') { i++; return list; }
                throw new FormatException("arr-sep");
            }
        }

        private static string StrVal(string s, ref int i)
        {
            i++; // 开引号
            var sb = new StringBuilder();
            while (true)
            {
                if (i >= s.Length) throw new FormatException("str-eof");
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) throw new FormatException("esc-eof");
                char e = s[i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException("u-eof");
                        sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16));
                        i += 4;
                        break;
                    default: throw new FormatException("esc");
                }
            }
        }

        private static object NumVal(string s, ref int i)
        {
            int start = i;
            while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '-' || s[i] == '+' || s[i] == '.' || s[i] == 'e' || s[i] == 'E')) i++;
            double d;
            if (!double.TryParse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                throw new FormatException("num");
            return d;
        }

        // 字符串字面量编码（请求体拼装用）
        public static string Encode(string s)
        {
            var sb = new StringBuilder("\"");
            if (s != null)
                foreach (char c in s)
                {
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20) sb.Append("\\u" + ((int)c).ToString("x4"));
                            else sb.Append(c);
                            break;
                    }
                }
            sb.Append('"');
            return sb.ToString();
        }
    }

    // DPAPI（crypt32，按当前 Windows 用户加密）。App Secret 落盘为 base64 密文，
    // 明文只在内存；换机器/换用户无法解密（需重新填写）
    internal static class DpCred
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob { public int cbData; public IntPtr pbData; }
        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern bool CryptProtectData(ref DataBlob input, string desc, IntPtr ent, int entLen, IntPtr prompt, int flags, ref DataBlob output);
        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr desc, IntPtr ent, int entLen, IntPtr prompt, int flags, ref DataBlob output);
        private const int UiForbidden = 0x1;

        private static DataBlob Blob(byte[] data)
        {
            DataBlob b = new DataBlob();
            b.cbData = data.Length;
            b.pbData = Marshal.AllocHGlobal(data.Length);
            Marshal.Copy(data, 0, b.pbData, data.Length);
            return b;
        }
        private static void Free(DataBlob b) { if (b.pbData != IntPtr.Zero) Marshal.FreeHGlobal(b.pbData); }

        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(plain);
                DataBlob inp = Blob(bytes), outp = new DataBlob();
                try
                {
                    if (!CryptProtectData(ref inp, "ChinaClock.Feishu", IntPtr.Zero, 0, IntPtr.Zero, UiForbidden, ref outp)) return "";
                    byte[] enc = new byte[outp.cbData];
                    Marshal.Copy(outp.pbData, enc, 0, outp.cbData);
                    return Convert.ToBase64String(enc);
                }
                finally { Free(inp); Free(outp); }
            }
            catch { return ""; }
        }

        public static string Unprotect(string base64)
        {
            if (string.IsNullOrEmpty(base64)) return "";
            try
            {
                byte[] bytes = Convert.FromBase64String(base64);
                DataBlob inp = Blob(bytes), outp = new DataBlob();
                try
                {
                    if (!CryptUnprotectData(ref inp, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero, UiForbidden, ref outp)) return "";
                    byte[] enc = new byte[outp.cbData];
                    Marshal.Copy(outp.pbData, enc, 0, outp.cbData);
                    return Encoding.UTF8.GetString(enc);
                }
                finally { Free(inp); Free(outp); }
            }
            catch { return ""; }
        }
    }

    // 飞书开放平台最小客户端：tenant_access_token（2h 缓存）+ 多维表格记录
    // + 云文档链接分享。全部 HTTPS REST（HttpWebRequest + Json），零第三方依赖。
    // 权限只需两个 scope：bitable:app（多维表格）与 drive:drive（自动建表后的链接分享）
    internal static class FeishuApi
    {
        public const string ConsoleUrl = "https://open.feishu.cn/app";
        public const string ScopeBitable = "bitable:app"; // 查看、评论、编辑和管理多维表格
        public const string ScopeDrive = "drive:drive";   // 查看、编辑和管理云空间中所有文件

        private static string _token = "";
        private static DateTime _tokenExp = DateTime.MinValue;
        private static readonly object _lock = new object();
        public static string LastError = "";

        static FeishuApi() { try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { } } // TLS 1.2

        private static string HttpJson(string url, string method, string body, string token, out int status)
        {
            status = 0;
            LastError = "";
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.ContentType = "application/json; charset=utf-8";
                req.UserAgent = "ChinaClock/1.0";
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                if (!string.IsNullOrEmpty(token)) req.Headers["Authorization"] = "Bearer " + token;
                if (body != null)
                {
                    byte[] bs = Encoding.UTF8.GetBytes(body);
                    req.ContentLength = bs.Length;
                    using (Stream st = req.GetRequestStream()) st.Write(bs, 0, bs.Length);
                }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    status = (int)resp.StatusCode;
                    return sr.ReadToEnd();
                }
            }
            catch (WebException ex)
            {
                HttpWebResponse er = ex.Response as HttpWebResponse;
                if (er != null)
                {
                    status = (int)er.StatusCode;
                    using (StreamReader sr = new StreamReader(er.GetResponseStream(), Encoding.UTF8)) LastError = sr.ReadToEnd();
                }
                else LastError = ex.Message;
                return null;
            }
            catch (Exception ex) { LastError = ex.Message; return null; }
        }

        // 飞书业务错误码 → 人类可读（权限缺失附引导）
        private static string Describe(Dictionary<string, object> d, string where)
        {
            int code = (int)Json.Num(d, "code", -1);
            string msg = Json.Str(d, "msg");
            string s = where + "失败：" + (code >= 0 ? "[" + code + "] " : "") +
                (msg != null && msg.Length > 0 ? msg : (LastError.Length > 0 ? LastError : "网络错误"));
            if (msg != null && (msg.IndexOf("permission", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("scope", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("权限") >= 0))
                s += "\n缺少 API 权限：开发者后台 → 权限管理，开通权限清单后重试";
            return s;
        }

        // tenant_access_token（应用身份）。2h 有效，本地缓存留 5 分钟余量；
        // 换 token 无需任何用户交互。失败返回 null 并置 LastError
        public static string GetToken(bool force)
        {
            lock (_lock)
            {
                if (!force && _token.Length > 0 && DateTime.Now < _tokenExp) return _token;
                if (Settings.FeishuAppId.Length == 0 || Settings.FeishuSecret.Length == 0)
                {
                    LastError = "未填写应用凭据";
                    return null;
                }
                int status;
                string body = "{\"app_id\":" + Json.Encode(Settings.FeishuAppId) +
                    ",\"app_secret\":" + Json.Encode(Settings.FeishuSecret) + "}";
                string resp = HttpJson("https://open.feishu.cn/open-apis/auth/v3/tenant_access_token/internal",
                    "POST", body, null, out status);
                Dictionary<string, object> d = Json.Obj(Json.Parse(resp));
                if (d == null) { if (LastError.Length == 0) LastError = "网络错误"; return null; }
                string tk = Json.Str(d, "tenant_access_token");
                if (string.IsNullOrEmpty(tk)) { LastError = Describe(d, "鉴权"); return null; }
                _token = tk;
                double exp = Json.Num(d, "expire", 7200);
                if (exp < 600) exp = 600;
                _tokenExp = DateTime.Now.AddSeconds(exp - 300);
                return _token;
            }
        }

        private static bool CodeOk(Dictionary<string, object> d) { return d != null && (int)Json.Num(d, "code", -1) == 0; }

        // 新建多维表格（含一个空数据表）。真实响应包裹在 data.app 下（实测）：
        // {"code":0,"data":{"app":{"app_token":..,"default_table_id":..,"url":..}},"msg":"success"}
        // 成功返回 app_token，并经 out 带回 default_table_id 与打开链接（可空）
        public static string BitableCreate(string name, out string tableId, out string url)
        {
            tableId = null;
            url = null;
            string tk = GetToken(false);
            if (tk == null) return null;
            int st;
            string resp = HttpJson("https://open.feishu.cn/open-apis/bitable/v1/apps", "POST",
                "{\"name\":" + Json.Encode(name) + "}", tk, out st);
            var top = Json.Obj(Json.Parse(resp));
            var data = top != null ? Json.Obj(Json.Val(top, "data")) : null;
            var app = data != null ? Json.Obj(Json.Val(data, "app")) : null;
            if (app == null || string.IsNullOrEmpty(Json.Str(app, "app_token")))
            {
                LastError = Describe(top, "创建表格");
                // code=0 却取不到字段 → 响应结构与预期不符，附原始片段便于定位
                if (top != null && (int)Json.Num(top, "code", -1) == 0)
                    LastError += "\n（响应结构与预期不符，原始内容：" + Truncate(resp, 200) + "）";
                return null;
            }
            tableId = Json.Str(app, "default_table_id");
            url = Json.Str(app, "url");
            return Json.Str(app, "app_token");
        }

        private static string Truncate(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= n ? s : s.Substring(0, n) + "…";
        }

        // 默认数据表 id（列表取第一个）
        public static string BitableDefaultTable(string appToken)
        {
            string tk = GetToken(false);
            if (tk == null) return null;
            int st;
            string resp = HttpJson("https://open.feishu.cn/open-apis/bitable/v1/apps/" + appToken + "/tables?page_size=20",
                "GET", null, tk, out st);
            var data = Json.Obj(Json.Val(Json.Obj(Json.Parse(resp)), "data"));
            List<object> items = data != null ? Json.Arr(Json.Val(data, "items")) : null;
            if (items != null && items.Count > 0)
            {
                var t = Json.Obj(items[0]);
                if (t != null && !string.IsNullOrEmpty(Json.Str(t, "table_id"))) return Json.Str(t, "table_id");
            }
            LastError = Describe(Json.Obj(Json.Parse(resp)), "读取数据表");
            return null;
        }

        // 注：meta（GET /apps/{token}）响应的 data.app 不含 url，打开链接只在建表
        // 响应里有——保存后复用，不做二次获取

        // 确保文本字段存在（type 1 = 多行文本）；已存在则跳过
        public static bool FieldEnsure(string appToken, string tableId, string fieldName)
        {
            string tk = GetToken(false);
            if (tk == null) return false;
            int st;
            string resp = HttpJson("https://open.feishu.cn/open-apis/bitable/v1/apps/" + appToken +
                "/tables/" + tableId + "/fields?page_size=100", "GET", null, tk, out st);
            var data = Json.Obj(Json.Val(Json.Obj(Json.Parse(resp)), "data"));
            List<object> items = data != null ? Json.Arr(Json.Val(data, "items")) : null;
            if (items == null) { LastError = Describe(Json.Obj(Json.Parse(resp)), "读取字段"); return false; }
            foreach (object o in items)
            {
                var f = Json.Obj(o);
                if (f != null && Json.Str(f, "field_name") == fieldName) return true;
            }
            string resp2 = HttpJson("https://open.feishu.cn/open-apis/bitable/v1/apps/" + appToken +
                "/tables/" + tableId + "/fields", "POST",
                "{\"field_name\":" + Json.Encode(fieldName) + ",\"type\":1}", tk, out st);
            if (!CodeOk(Json.Obj(Json.Parse(resp2)))) { LastError = Describe(Json.Obj(Json.Parse(resp2)), "创建字段"); return false; }
            return true;
        }

        // Bitable 文本字段取值：search 返回 segment 数组 [{"text":..}]，兼容纯字符串
        internal static string FieldText(object v)
        {
            List<object> arr = v as List<object>;
            if (arr != null)
            {
                var sb = new StringBuilder();
                foreach (object seg in arr)
                {
                    var sd = Json.Obj(seg);
                    if (sd != null) { string t = Json.Str(sd, "text"); if (t != null) sb.Append(t); }
                    else if (seg is string) sb.Append((string)seg);
                }
                return sb.ToString();
            }
            return v as string;
        }

        // 全量拉取记录（分页）→ 平行数组 lines/ids（lines[i] 对应 ids[i]）
        // 审查 T05：page_size/page_token 是 URL query 参数（官方 SDK 走 add_query），
        // 放进 JSON body 会被忽略 → 多页表格反复读第一页。另加重复游标/空游标/页数上限保护
        public static bool RecordsLoad(string appToken, string tableId, List<string> lines, List<string> ids)
        {
            string tk = GetToken(false);
            if (tk == null) return false;
            lines.Clear();
            ids.Clear();
            string pageToken = null;
            var seenTokens = new HashSet<string>();
            const int MaxPages = 200; // 500/页 × 200 = 10 万条封顶，防游标异常时的无限循环
            int pages = 0;
            while (true)
            {
                string url = "https://open.feishu.cn/open-apis/bitable/v1/apps/" + appToken +
                    "/tables/" + tableId + "/records/search?page_size=500" +
                    (pageToken != null ? "&page_token=" + Uri.EscapeDataString(pageToken) : "");
                int st;
                string resp = HttpJson(url, "POST", "{}", tk, out st);
                var d = Json.Obj(Json.Parse(resp));
                var data = Json.Obj(Json.Val(d, "data"));
                if (!CodeOk(d) || data == null) { LastError = Describe(d, "读取记录"); return false; }
                List<object> items = Json.Arr(Json.Val(data, "items"));
                if (items != null)
                    foreach (object o in items)
                    {
                        var rec = Json.Obj(o);
                        if (rec == null) continue;
                        var fields = Json.Obj(Json.Val(rec, "fields"));
                        string rid = Json.Str(rec, "record_id");
                        string line = fields != null ? FieldText(Json.Val(fields, FieldAgenda)) : null;
                        // 占位保持 lines/ids 平行（缺 record_id 的记录用空串，删除阶段跳过）
                        ids.Add(rid ?? "");
                        lines.Add(line != null ? line.Trim() : "");
                    }
                if (!(Json.Val(data, "has_more") is bool) || !(bool)Json.Val(data, "has_more")) break;
                pageToken = Json.Str(data, "page_token");
                if (string.IsNullOrEmpty(pageToken)) { LastError = "远端分页返回空 page_token，已中止读取以防空转"; return false; }
                if (!seenTokens.Add(pageToken)) { LastError = "远端分页游标重复，已中止读取"; return false; }
                if (++pages >= MaxPages) { LastError = "远端记录超过 " + MaxPages + " 页，超出同步能力上限"; return false; }
            }
            return true;
        }

        // Bitable 字段名统一常量（审查 T04）：建表/上传/读取共用，杜绝建「解析（自动生成）」
        // 而写「解析」导致新表缺列、上传整批失败的契约断裂。旧版本建出的
        // 「解析（自动生成）」列留作展示残留，不迁移也无害
        public const string FieldAgenda = "日程";
        public const string FieldParse = "解析";

        // 批量新增（≤400/次，多维表格上限 500 内留余量）；fields：日程=原文，解析=可读摘要
        public static bool RecordsCreate(string appToken, string tableId, List<string> lines)
        {
            string tk = GetToken(false);
            if (tk == null) return false;
            for (int start = 0; start < lines.Count; start += 400)
            {
                var sb = new StringBuilder("{\"records\":[");
                int end = Math.Min(start + 400, lines.Count);
                for (int i = start; i < end; i++)
                {
                    if (i > start) sb.Append(',');
                    sb.Append("{\"fields\":{\"").Append(FieldAgenda).Append("\":").Append(Json.Encode(lines[i]))
                        .Append(",\"").Append(FieldParse).Append("\":").Append(Json.Encode(FeishuSync.DescribeLine(lines[i]))).Append("}}");
                }
                sb.Append("]}");
                int st;
                string resp = HttpJson("https://open.feishu.cn/open-apis/bitable/v1/apps/" + appToken +
                    "/tables/" + tableId + "/records/batch_create", "POST", sb.ToString(), tk, out st);
                if (!CodeOk(Json.Obj(Json.Parse(resp)))) { LastError = Describe(Json.Obj(Json.Parse(resp)), "上传日程"); return false; }
            }
            return true;
        }

        // 批量删除（≤400/次）
        public static bool RecordsDelete(string appToken, string tableId, List<string> recordIds)
        {
            string tk = GetToken(false);
            if (tk == null) return false;
            for (int start = 0; start < recordIds.Count; start += 400)
            {
                var sb = new StringBuilder("{\"records\":[");
                int end = Math.Min(start + 400, recordIds.Count);
                for (int i = start; i < end; i++)
                {
                    if (i > start) sb.Append(',');
                    sb.Append(Json.Encode(recordIds[i]));
                }
                sb.Append("]}");
                int st;
                string resp = HttpJson("https://open.feishu.cn/open-apis/bitable/v1/apps/" + appToken +
                    "/tables/" + tableId + "/records/batch_delete", "POST", sb.ToString(), tk, out st);
                if (!CodeOk(Json.Obj(Json.Parse(resp)))) { LastError = Describe(Json.Obj(Json.Parse(resp)), "删除日程"); return false; }
            }
            return true;
        }

        // 链接分享设为"组织内获得链接的人可编辑"（个人租户=仅自己，隐私等价私有）。
        // 注意范围（审查 T18）：多成员租户中，拿到链接的租户成员拥有较宽编辑能力——
        // 如需收紧，请在飞书表格里手动改为"仅本人/指定成员"。外部分享显式关闭。失败不阻断同步
        public static bool LinkShareEnable(string appToken)
        {
            string tk = GetToken(false);
            if (tk == null) return false;
            int st;
            string resp = HttpJson("https://open.feishu.cn/open-apis/drive/v1/permissions/" + appToken +
                "/public?type=bitable&need_notification=false", "PATCH",
                "{\"link_share_entity\":\"tenant_editable\",\"external_access\":false}", tk, out st);
            return CodeOk(Json.Obj(Json.Parse(resp)));
        }
    }

    // 同步引擎：三方行集合合并 + 轮询。由 _bgTimer（15s）触发 MaybePoll 节流，
    // 实际网络操作在 ThreadPool；完成后切回 UI 线程刷新日程/弹气泡
    internal static class FeishuSync
    {
        public static readonly string StatePath = Path.Combine(AgendaStore.DataDir, "feishu-sync-state.txt");

        private static DateTime _lastPoll = DateTime.MinValue;
        private static bool _busy;
        private static DateTime _pushDue = DateTime.MinValue;   // 编辑后尽快推送
        private static DateTime _lastErrNotify = DateTime.MinValue; // 同一错误 30 分钟内只弹一次
        private static string _lastErrText = "";

        // ClockForm 注入的 UI 钩子（已在 UI 线程调用）：气泡通知 / 日程变更刷新
        internal static Action<string, string> Notify;
        internal static Action ApplyUi;

        // 日程编辑器保存后立即推送（不影响轮询节流）
        public static void PushSoon() { if (Settings.FeishuEnabled) _pushDue = DateTime.Now; }

        public static void MaybePoll(ClockForm clock)
        {
            if (!Settings.FeishuEnabled) return;
            if (Settings.FeishuAppId.Length == 0 || Settings.FeishuSecretEnc.Length == 0) return;
            if (Settings.FeishuTableApp.Length == 0 || Settings.FeishuTableId.Length == 0) return;
            if (_busy) return;
            int intervalMin = Settings.FeishuPollMinutes;
            if (intervalMin < 1) intervalMin = 2;
            bool due = _pushDue != DateTime.MinValue || (DateTime.Now - _lastPoll).TotalMinutes >= intervalMin;
            if (!due) return;
            _busy = true;
            _lastPoll = DateTime.Now;
            _pushDue = DateTime.MinValue;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                bool changed = false, fatal = false;
                string msg = SyncOnce(out changed, out fatal);
                try
                {
                    clock.BeginInvoke((MethodInvoker)delegate
                    {
                        if (changed && ApplyUi != null) { try { ApplyUi(); } catch { } }
                        if (Notify != null)
                        {
                            if (changed) Notify("飞书同步", msg);
                            else if (fatal && (msg != _lastErrText || (DateTime.Now - _lastErrNotify).TotalMinutes > 30))
                            {
                                _lastErrText = msg;
                                _lastErrNotify = DateTime.Now;
                                Notify("飞书同步失败", msg);
                            }
                        }
                    });
                }
                catch { }
                _busy = false;
            });
        }

        // 单次完整同步（轮询与"立即同步"共用，须在后台线程调用）。
        // changed=本地或远端内容发生变更；fatal=失败（保留旧快照，下次自动重试）。
        // 返回状态文本（成功时同时写入 Settings.FeishuLastSync）
        public static string SyncOnce(out bool changed, out bool fatal)
        {
            lock (_syncLock) { return SyncOnceInner(out changed, out fatal); }
        }

        private static readonly object _syncLock = new object();

        private static string SyncOnceInner(out bool changed, out bool fatal)
        {
            changed = false;
            fatal = false;
            if (Settings.FeishuTableApp.Length == 0 || Settings.FeishuTableId.Length == 0)
            {
                fatal = true;
                return "尚未连接飞书表格，请先在 设置 → 飞书同步 中完成连接";
            }
            string token = FeishuApi.GetToken(false);
            if (token == null) { fatal = true; return FeishuApi.LastError; }

            List<string> ids = new List<string>();
            List<string> remote = new List<string>();
            if (!FeishuApi.RecordsLoad(Settings.FeishuTableApp, Settings.FeishuTableId, remote, ids))
            {
                fatal = true;
                return FeishuApi.LastError + "（表格可能被删除，可在飞书同步设置中重新连接）";
            }

            // 恢复未完成的提交（审查 S03）：上轮快照写失败时 pending 文件里存着
            // "已应用但未落快照"的状态。先把它补写成快照——共同基线回到那一刻，
            // 否则下一轮会拿旧快照把远端已删的条目当本地新增重新上传（删除复活）。
            // 补写失败 → 本轮直接中止，不做任何差异推导。
            if (PendingExists())
            {
                List<string> pending = LoadPending();
                if (!SaveSnapshot(pending, Settings.FeishuTableApp))
                {
                    fatal = true;
                    return "同步状态未恢复（快照不可写），本轮已跳过以避免误删误传；请关闭占用该文件的程序后重试。";
                }
                ClearPending();
            }

            // 身份统一按规范形（审查 R03 路径A）：远端手机端可能写 yearly 5-20|x，
            // 本地落盘规范化为 每年 05-20|x——按原文比较会把规范化后的本地行当
            // "新增"，远端一删就复活。三方（本地/远端/快照）一律 CanonicalLine 后再合并
            var remoteCanon = new List<string>();
            var canonToIds = new Dictionary<string, List<string>>();
            var unparsedIds = new List<string>();          // 远端无法解析的行（审查 S04）
            var unparsedLines = new List<string>();        // 远端无法解析的原文（保留待修复）
            for (int i = 0; i < remote.Count && i < ids.Count; i++)
            {
                string raw = remote[i] != null ? remote[i].Trim() : "";
                if (raw.Length == 0) { if (ids[i].Length > 0) _emptyFieldIds.Add(ids[i]); continue; } // 空日程列的记录视为待清理
                string c = AgendaStore.CanonicalLine(raw);
                if (AgendaStore.ParseLine(raw) == null)
                {
                    // 无法解析的远端行（手机端半输入/非法日期）：既不参与合并、也不参与
                    // 删除推导——否则本地解析丢弃它后，下一轮会当成"本地删除"把远端记录删掉
                    if (ids[i].Length > 0) unparsedIds.Add(ids[i]);
                    unparsedLines.Add(raw);
                    continue;
                }
                List<string> idList;
                if (!canonToIds.TryGetValue(c, out idList)) { idList = new List<string>(); canonToIds[c] = idList; remoteCanon.Add(c); }
                if (ids[i].Length > 0) idList.Add(ids[i]);
            }
            List<string> prev = AgendaStore.CanonicalLines(LoadSnapshot()); // 旧快照含原文别名时迁移到规范形

            // 本地提交事务（审查 S02）：远端请求在锁外，但"读本地 → 合并 → 落盘"必须在
            // 同一临界区内完成——期间 MCP 写入的条目会被这轮读到的最新本地包含，不会被
            // 上一轮读到的旧快照覆盖。临界区只含本地文件操作，不含网络请求。
            List<string> local, merged;
            List<string> addedRemote;
            bool localChanged;
            {
                bool acquired;
                using (IDisposable lk = AgendaStore.TryAcquireFileLock(out acquired))
                {
                    if (!acquired)
                    {
                        fatal = true;
                        return "agenda.txt 正被其他写入方占用，本轮同步已跳过（稍后自动重试）。";
                    }
                    List<string> localRaw;
                    if (!AgendaStore.TryValidLines(out localRaw))
                    {
                        fatal = true;
                        return "读取本地日程失败，本轮同步已跳过：" + (AgendaStore.LoadError ?? "IO 错误");
                    }
                    local = AgendaStore.CanonicalLines(localRaw);
                    merged = Merge(prev, local, remoteCanon);
                    // 远端未解析行保留为待修复条目写回本地（用户可见、可手工改），
                    // 但不进合并集合
                    if (unparsedLines.Count > 0)
                    {
                        var mergedAll = new List<string>(merged);
                        foreach (string u in unparsedLines) mergedAll.Add(u);
                        merged = mergedAll;
                    }

                    addedRemote = new List<string>();
                    var lset = new HashSet<string>(local);
                    foreach (string s in merged) if (!lset.Contains(s) && !unparsedLines.Contains(s)) addedRemote.Add(s);
                    localChanged = !SameSet(local, merged);
                    if (localChanged)
                    {
                        if (!AgendaStore.ReplaceAll(merged))
                        {
                            fatal = true;
                            return "写入本地日程失败，本轮同步已跳过：" + (AgendaStore.LoadError ?? "IO 错误");
                        }
                        changed = true;
                    }
                }
            }

            // 远端更新（本地来的变更）：canonical 形式对位 record_id（别名行也能对上）
            List<string> toAdd = new List<string>();
            var rset = new HashSet<string>(remoteCanon);
            foreach (string s in merged) if (!rset.Contains(s) && !unparsedLines.Contains(s)) toAdd.Add(s);
            List<string> toDel = new List<string>();
            var mset = new HashSet<string>(merged);
            foreach (KeyValuePair<string, List<string>> kv in canonToIds)
                if (!mset.Contains(kv.Key))
                    foreach (string rid in kv.Value) toDel.Add(rid);
            foreach (string rid in _emptyFieldIds) toDel.Add(rid); // 空日程列记录清理
            _emptyFieldIds = new List<string>();
            // 远端无法解析的行不删除（审查 S04）：它可能是用户正在编辑的半成品
            if (toAdd.Count > 0 && !FeishuApi.RecordsCreate(Settings.FeishuTableApp, Settings.FeishuTableId, toAdd))
            {
                fatal = true;
                return FeishuApi.LastError;
            }
            if (toDel.Count > 0 && !FeishuApi.RecordsDelete(Settings.FeishuTableApp, Settings.FeishuTableId, toDel))
            {
                fatal = true;
                return FeishuApi.LastError;
            }
            if (toAdd.Count > 0 || toDel.Count > 0)
            {
                // 校验远端确实收敛到 merged（按规范形集合），否则保留旧快照下次重试
                List<string> vLines = new List<string>(), vIds = new List<string>();
                if (!FeishuApi.RecordsLoad(Settings.FeishuTableApp, Settings.FeishuTableId, vLines, vIds)
                    || !SameSet(AgendaStore.CanonicalLines(vLines), merged))
                {
                    fatal = true;
                    return "远端未收敛，将在下次轮询重试：" + FeishuApi.LastError;
                }
                changed = true;
            }

            // 快照提交（审查 S03）：写失败不再只报错——先把"已应用状态"落到 pending
            // 文件（原子写），下轮据此恢复共同基线；否则旧快照会让远端删除复活
            if (!SaveSnapshot(merged, Settings.FeishuTableApp))
            {
                WritePending(merged);
                fatal = true;
                return "同步已应用，但快照写入失败——已记录待恢复状态，下轮同步将先恢复共同基线再继续（期间远端删除不会被复活）。";
            }
            ClearPending();
            Settings.FeishuLastSync = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            Settings.Save();
            string head = "已是最新，共 " + merged.Count + " 条日程";
            if (addedRemote.Count > 0 || toAdd.Count > 0 || toDel.Count > 0)
            {
                head = "已同步，共 " + merged.Count + " 条日程";
                if (addedRemote.Count > 0) head += " · 拉取 " + addedRemote.Count;
                if (toAdd.Count > 0) head += " · 上传 " + toAdd.Count;
                if (toDel.Count > 0) head += " · 删除 " + toDel.Count;
            }
            return head;
        }

        // 本轮扫描中"日程列为空"的记录 id（CanonicalLine 为空串；结束时并入待删除）
        private static List<string> _emptyFieldIds = new List<string>();

        // 向导"连接"：保存凭据（DPAPI 加密）→ 鉴权 → 建表/复用 → 字段/链接分享 →
        // 首次全量同步。无用户交互；返回状态文本（成功含表格链接）
        public static string Connect(string appId, string secret)
        {
            if (appId == null || appId.Trim().Length == 0) return "App ID 不能为空";
            if ((secret == null || secret.Length == 0) && Settings.FeishuSecretEnc.Length == 0) return "App Secret 不能为空";
            if (secret != null && secret.Length > 0)
            {
                string enc = DpCred.Protect(secret);
                if (enc.Length == 0) return "凭据加密失败（DPAPI 不可用）";
                Settings.FeishuSecretEnc = enc;
            }
            Settings.FeishuAppId = appId.Trim();
            Settings.Save();

            string token = FeishuApi.GetToken(true);
            if (token == null) return FeishuApi.LastError + "\n请检查 App ID / App Secret，以及应用是否已启用";

            // 已配置过表格 → 先校验可读；可读则复用并补齐字段/分享（幂等）；被删则走重建
            if (Settings.FeishuTableApp.Length > 0)
            {
                List<string> probe = new List<string>(), probeIds = new List<string>();
                if (!FeishuApi.RecordsLoad(Settings.FeishuTableApp, Settings.FeishuTableId, probe, probeIds))
                {
                    Settings.FeishuTableApp = "";
                    Settings.FeishuTableId = "";
                    Settings.FeishuDocUrl = "";
                }
                else
                {
                    if (!FeishuApi.FieldEnsure(Settings.FeishuTableApp, Settings.FeishuTableId, FeishuApi.FieldAgenda)) return FeishuApi.LastError;
                    FeishuApi.FieldEnsure(Settings.FeishuTableApp, Settings.FeishuTableId, FeishuApi.FieldParse); // 展示列，失败不阻断
                    FeishuApi.LinkShareEnable(Settings.FeishuTableApp); // 手机端打开用；失败可在文档里手动设置分享
                }
            }
            if (Settings.FeishuTableApp.Length == 0)
            {
                string tid, docUrl;
                string appToken = FeishuApi.BitableCreate(Brand.DisplayName + " · 日程同步", out tid, out docUrl);
                if (appToken == null) return FeishuApi.LastError;
                if (string.IsNullOrEmpty(tid)) tid = FeishuApi.BitableDefaultTable(appToken); // 兜底：列表取第一个
                if (string.IsNullOrEmpty(tid)) return FeishuApi.LastError;
                Settings.FeishuTableApp = appToken;
                Settings.FeishuTableId = tid;
                if (!FeishuApi.FieldEnsure(appToken, tid, FeishuApi.FieldAgenda)) return FeishuApi.LastError;
                FeishuApi.FieldEnsure(appToken, tid, FeishuApi.FieldParse); // 展示列，失败不阻断
                FeishuApi.LinkShareEnable(appToken);
                Settings.FeishuDocUrl = docUrl != null ? docUrl : "";
                SaveSnapshot(new List<string>(), appToken); // 新空表：从零开始（本地全量上传、无删除）
                Settings.Save();
            }

            Settings.FeishuEnabled = true;
            Settings.Save();

            bool changed, fatal;
            string msg = SyncOnce(out changed, out fatal);
            if (fatal) return "已连接，但首次同步失败：" + msg;
            return "已连接并完成首次同步：" + msg + (Settings.FeishuDocUrl.Length > 0 ? "\n" + Settings.FeishuDocUrl : "");
        }

        // ---------- 三方合并（纯函数，--selftest 覆盖） ----------

        // prev=上次两端共同状态；本地/远端各自的增删都生效。同一行文本两端同时
        // 改（=一边删旧行一边加新行）时两个新行都保留，宁多勿丢。
        // 快照丢失（首连/换表/删状态文件）时 prev=∅ → 只并集、不产生删除，防误删
        internal static List<string> Merge(List<string> prev, List<string> local, List<string> remote)
        {
            var P = new HashSet<string>(prev);
            var L = new HashSet<string>(local);
            var R = new HashSet<string>(remote);
            var addedL = new HashSet<string>(L); addedL.ExceptWith(P);
            var removedL = new HashSet<string>(P); removedL.ExceptWith(L);
            var addedR = new HashSet<string>(R); addedR.ExceptWith(P);
            var removedR = new HashSet<string>(P); removedR.ExceptWith(R);
            var result = new HashSet<string>(P);
            result.IntersectWith(L);
            result.IntersectWith(R);
            foreach (string s in addedL) if (!removedR.Contains(s)) result.Add(s);
            foreach (string s in addedR) if (!removedL.Contains(s)) result.Add(s);
            List<string> list = new List<string>(result);
            list.Sort(CompareLines);
            return list;
        }

        internal static bool SameSet(List<string> a, List<string> b)
        {
            var sa = new HashSet<string>(a);
            var sb = new HashSet<string>(b);
            if (sa.Count != sb.Count) return false;
            foreach (string s in sa) if (!sb.Contains(s)) return false;
            return true;
        }

        // 行排序键：倒数 → 农历每年 → 公历每年 → 一次性（按日期/时间），与
        // AgendaStore.WriteFile 的分组顺序一致；同文本天然稳定
        internal static int Rank(AgendaItem it)
        {
            return it.Countdown ? 0 : (it.LunarMonth > 0 ? 1 : (it.SolarMonth > 0 ? 2 : 3));
        }

        internal static int CompareLines(string a, string b)
        {
            AgendaItem x = AgendaStore.ParseLine(a), y = AgendaStore.ParseLine(b);
            int rx = x != null ? Rank(x) : 9, ry = y != null ? Rank(y) : 9;
            if (rx != ry) return rx - ry;
            if (x != null && y != null)
            {
                if (rx == 1) { int c = (x.LunarMonth * 100 + x.LunarDay) - (y.LunarMonth * 100 + y.LunarDay); if (c != 0) return c; }
                if (rx == 2) { int c = (x.SolarMonth * 100 + x.SolarDay) - (y.SolarMonth * 100 + y.SolarDay); if (c != 0) return c; }
                if (rx == 3)
                {
                    int c = x.Date.CompareTo(y.Date);
                    if (c != 0) return c;
                    c = string.CompareOrdinal(x.Time ?? "", y.Time ?? "");
                    if (c != 0) return c;
                }
            }
            return string.CompareOrdinal(a, b);
        }

        // 远端「解析」列展示文本（手机端可读；权威内容在「日程」列）
        public static string DescribeLine(string line)
        {
            AgendaItem it = AgendaStore.ParseLine(line);
            if (it == null) return "";
            var sb = new StringBuilder();
            if (it.Countdown) sb.Append("倒数日 " + it.Date.ToString("yyyy-MM-dd") + " ");
            else if (it.LunarMonth > 0) sb.Append("农历每年 " + it.LunarMonth.ToString("00") + "-" + it.LunarDay.ToString("00") + " ");
            else if (it.SolarMonth > 0) sb.Append("每年 " + it.SolarMonth.ToString("00") + "-" + it.SolarDay.ToString("00") + " ");
            else
            {
                sb.Append(it.Date.ToString("yyyy-MM-dd"));
                if (it.EndDate > it.Date) sb.Append(" 至 " + it.EndDate.ToString("yyyy-MM-dd"));
                sb.Append(" ");
            }
            if (it.AdvanceDays > 0) sb.Append("提前" + it.AdvanceDays + "天 ");
            sb.Append(it.Time != null ? it.Time + " " + it.Text : it.Text);
            return sb.ToString().Trim();
        }

        // ---------- 快照状态（feishu-sync-state.txt） ----------

        private const string SnapMark = "# ChinaClock 飞书同步快照（勿手改）";

        // 返回 false=快照写入失败（审查 R03 路径B：此前 void+catch{} 吞错，磁盘上仍是
        // 旧快照，下一轮会把远端删除"复活"；失败必须可见）
        public static bool SaveSnapshot(List<string> lines, string tableApp)
        {
            return SaveSnapshotTo(StatePath, lines, tableApp);
        }

        public static List<string> LoadSnapshot()
        {
            return LoadSnapshotFrom(StatePath, Settings.FeishuTableApp);
        }

        // 原子写（审查 S03）：临时文件 + File.Replace，读者永远看到完整快照，
        // 不会读到写了一半的内容
        public static bool SaveSnapshotTo(string path, List<string> lines, string tableApp)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                List<string> outp = new List<string>();
                outp.Add(SnapMark);
                outp.Add("table=" + (tableApp ?? ""));
                outp.Add("---");
                foreach (string s in lines) if (s.Length > 0) outp.Add(s);
                string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
                File.WriteAllLines(tmp, outp.ToArray());
                try { File.Replace(tmp, path, null); }
                catch (PlatformNotSupportedException) { File.Copy(tmp, path, true); File.Delete(tmp); }
                catch (IOException) { File.Copy(tmp, path, true); File.Delete(tmp); }
                return true;
            }
            catch { return false; }
        }

        // ---- pending 状态（审查 S03）----
        // 快照写失败时的可恢复检查点：记录"已应用但未落快照"的共同状态。
        // 下轮同步先把 pending 补写成快照（基线恢复），再继续差异推导——
        // 旧基线会把远端已删条目当本地新增重新上传（删除复活）
        public static readonly string PendingPath = Path.Combine(AgendaStore.DataDir, "feishu-sync-pending.txt");

        public static bool PendingExists()
        {
            try { return File.Exists(PendingPath); } catch { return false; }
        }

        public static List<string> LoadPending()
        {
            return LoadSnapshotFrom(PendingPath, Settings.FeishuTableApp);
        }

        public static bool WritePending(List<string> lines)
        {
            return SaveSnapshotTo(PendingPath, lines, Settings.FeishuTableApp);
        }

        public static void ClearPending()
        {
            try { if (File.Exists(PendingPath)) File.Delete(PendingPath); } catch { }
        }

        // tableApp≠快照记录的表 → 作废返回空（换表只增不删，防误删）。
        // 旧行迁移：旧快照可能含别名/不补零原文，统一规范化到当前身份口径
        public static List<string> LoadSnapshotFrom(string path, string tableApp)
        {
            try
            {
                if (!File.Exists(path)) return new List<string>();
                string[] raw = File.ReadAllLines(path);
                if (raw.Length == 0 || !raw[0].StartsWith(SnapMark)) return new List<string>();
                string table = "";
                bool body = false;
                var list = new List<string>();
                var seen = new HashSet<string>();
                for (int i = 1; i < raw.Length; i++)
                {
                    string t = raw[i].Trim();
                    if (!body)
                    {
                        if (t.StartsWith("table=")) table = t.Substring(6);
                        else if (t == "---") body = true;
                        continue;
                    }
                    // 日程行不可能是 "table=" 或 "---"（ParseLine 不认），头部字段不会串进正文
                    if (t.Length > 0 && seen.Add(t)) list.Add(t);
                }
                if (table.Length > 0 && table != tableApp) return new List<string>();
                return AgendaStore.CanonicalLines(list);
            }
            catch { return new List<string>(); }
        }

        public static void DeleteSnapshot()
        {
            try { if (File.Exists(StatePath)) File.Delete(StatePath); } catch { }
        }
    }

    // 飞书同步设置/向导（设置窗「飞书同步…」进入）。三步：建应用 → 填凭据 → 开同步。
    // 操作即时生效（无保存按钮），App Secret 经 DPAPI 加密存入 settings.ini
    internal sealed class FeishuSyncForm : Form
    {
        private TextBox _tbAppId, _tbSecret;
        private Label _lblStatus, _lblLast;
        private CheckBox _cbEnable;
        private ComboBox _cboPoll;
        private bool _loading; // LoadFromSettings 期间抑制事件
        private static readonly int[] PollOptions = { 1, 2, 5, 10 };

        public FeishuSyncForm()
        {
            Text = "飞书同步 · 日程多端互通";
            Icon = AppIcon.Shared;          // 标题栏/Alt-Tab 处显示品牌图标
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            TopMost = true; // 模态只锁设置窗，挡不住其他程序窗口：置顶保证不被覆盖、随时可点
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(504, 644);
            PanelPalette P = PanelPalette.Load();
            BackColor = P.Back;
            ForeColor = P.Text; // GroupBox 标题与未显式设色的 Label 跟随主题
            Font = new Font("Microsoft YaHei UI", 9F);

            // ---- 第 1 步 · 创建应用 / 机器人 / 权限 ----
            GroupBox g1 = new GroupBox();
            g1.Text = "第 1 步 · 创建应用 / 添加机器人 / 开通权限（约 2 分钟）";
            g1.Location = new Point(12, 10);
            g1.Size = new Size(480, 230);
            Label gl0 = new Label();
            gl0.Text = "数据只写入你自己的飞书云文档，不经过任何第三方服务器；Secret 加密保存在本机。";
            gl0.Location = new Point(16, 20); gl0.AutoSize = true; gl0.ForeColor = P.Sub;
            Label glGuide = new Label();
            glGuide.Location = new Point(16, 42);
            glGuide.Size = new Size(452, 140);
            glGuide.AutoSize = false;
            glGuide.ForeColor = P.Text;
            glGuide.Text =
                "① 开发者后台 →「创建企业自建应用」（名称随意）\r\n" +
                "     「凭证与基础信息」页可查 App ID / App Secret\r\n" +
                "② 左侧「添加应用能力」→ 添加「机器人」\r\n" +
                "③ 左侧「权限管理」→「批量导入/导出权限」\r\n" +
                "     粘贴复制的 JSON →「下一步，确认新增权限」→「申请开通」\r\n" +
                "④ 权限显示「待管理员审核」→ admin.feishu.cn → 应用审核 通过\r\n" +
                "     （个人租户你就是管理员，秒过）\r\n" +
                "⑤ 无需发布版本；顶部“发布后方可生效”提示可先忽略";
            RoundButton btnConsole = NewRb(P, "打开开发者后台", 148, 28, false);
            btnConsole.Location = new Point(16, 190);
            btnConsole.Click += delegate { try { Process.Start(FeishuApi.ConsoleUrl); } catch (Exception ex) { Status("打开浏览器失败：" + ex.Message); } };
            RoundButton btnCopyScopes = NewRb(P, "复制权限 JSON", 148, 28, false);
            btnCopyScopes.Location = new Point(172, 190);
            btnCopyScopes.Click += delegate
            {
                try
                {
                    // 与控制台「批量导入/导出权限」对话框的原生格式一致（scopes.tenant 数组）
                    Clipboard.SetText(
                        "{\r\n  \"scopes\": {\r\n    \"tenant\": [\r\n      \"" +
                        FeishuApi.ScopeBitable + "\",\r\n      \"" + FeishuApi.ScopeDrive +
                        "\"\r\n    ]\r\n  }\r\n}");
                    Status("已复制权限 JSON → 权限管理 →「批量导入/导出权限」→ 粘贴 →「下一步，确认新增权限」");
                }
                catch (Exception ex) { Status("复制失败：" + ex.Message); }
            };
            RoundButton btnAppPage = NewRb(P, "打开应用设置页", 148, 28, false);
            btnAppPage.Location = new Point(328, 190);
            btnAppPage.Click += delegate
            {
                string id = _tbAppId.Text.Trim();
                if (id.Length == 0) { Status("先填写 App ID，可直达该应用的设置页"); return; }
                try { Process.Start("https://open.feishu.cn/app/" + id); }
                catch (Exception ex) { Status("打开浏览器失败：" + ex.Message); }
            };
            g1.Controls.AddRange(new Control[] { gl0, glGuide, btnConsole, btnCopyScopes, btnAppPage });
            Controls.Add(g1);

            // ---- 第 2 步 · 凭据与连接 ----
            GroupBox g2 = new GroupBox();
            g2.Text = "第 2 步 · 填入凭据并连接";
            g2.Location = new Point(12, 248);
            g2.Size = new Size(480, 216);
            Label lId = new Label();
            lId.Text = "App ID"; lId.Location = new Point(16, 30); lId.AutoSize = true;
            _tbAppId = new TextBox();
            _tbAppId.Location = new Point(90, 26); _tbAppId.Size = new Size(376, 24);
            _tbAppId.BackColor = P.Dark ? Color.FromArgb(40, 40, 40) : Color.White;
            _tbAppId.ForeColor = P.Text;
            _tbAppId.BorderStyle = BorderStyle.FixedSingle;
            Label lSec = new Label();
            lSec.Text = "App Secret"; lSec.Location = new Point(16, 62); lSec.AutoSize = true;
            _tbSecret = new TextBox();
            _tbSecret.Location = new Point(90, 58); _tbSecret.Size = new Size(376, 24);
            _tbSecret.BackColor = P.Dark ? Color.FromArgb(40, 40, 40) : Color.White;
            _tbSecret.ForeColor = P.Text;
            _tbSecret.BorderStyle = BorderStyle.FixedSingle;
            _tbSecret.PasswordChar = '●';
            Label lHint = new Label();
            lHint.Text = "Secret 留空 = 沿用已保存的凭据（加密存储、不回显）";
            lHint.Location = new Point(90, 86); lHint.AutoSize = true; lHint.ForeColor = P.Sub;
            RoundButton btnConnect = NewRb(P, "连接并自动建表", 160, 30, true);
            btnConnect.Location = new Point(16, 114);
            btnConnect.Click += delegate
            {
                string appId = _tbAppId.Text.Trim();
                string secret = _tbSecret.Text;
                if (appId.Length == 0) { Status("请填写 App ID（开发者后台 → 凭证与基础信息）"); return; }
                if (secret.Length == 0 && Settings.FeishuSecretEnc.Length == 0) { Status("请填写 App Secret"); return; }
                btnConnect.Enabled = false;
                Status("正在连接…（鉴权 → 建表 → 字段 → 首次上传）");
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    string msg = FeishuSync.Connect(appId, secret);
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            btnConnect.Enabled = true;
                            Status(msg);
                            LoadFromSettings();
                        });
                    }
                    catch { }
                });
            };
            RoundButton btnDisconnect = NewRb(P, "断开并清除凭据", 160, 30, false);
            btnDisconnect.Location = new Point(186, 114);
            btnDisconnect.Click += delegate
            {
                if (MessageBox.Show("断开飞书同步并清除已保存的凭据？\n本地日程文件不受影响；云端表格保留（重新填入凭据可复用）。",
                    Brand.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                Settings.FeishuEnabled = false;
                Settings.FeishuAppId = "";
                Settings.FeishuSecretEnc = "";
                Settings.FeishuTableApp = "";
                Settings.FeishuTableId = "";
                Settings.FeishuDocUrl = "";
                Settings.FeishuLastSync = "";
                Settings.Save();
                FeishuSync.DeleteSnapshot();
                LoadFromSettings();
                Status("已断开。云端表格仍保留，随时可重新连接。");
            };
            _lblStatus = new Label();
            _lblStatus.Location = new Point(16, 152);
            _lblStatus.Size = new Size(452, 52);
            _lblStatus.AutoSize = false;
            _lblStatus.ForeColor = P.Sub;
            g2.Controls.AddRange(new Control[] { lId, _tbAppId, lSec, _tbSecret, lHint, btnConnect, btnDisconnect, _lblStatus });
            Controls.Add(g2);

            // ---- 第 3 步 · 同步 ----
            GroupBox g3 = new GroupBox();
            g3.Text = "第 3 步 · 同步";
            g3.Location = new Point(12, 472);
            g3.Size = new Size(480, 124);
            _cbEnable = new CheckBox();
            _cbEnable.Text = "启用同步（日程与手机/其他电脑自动互通）";
            _cbEnable.Location = new Point(16, 26); _cbEnable.AutoSize = true;
            _cbEnable.CheckedChanged += delegate
            {
                if (_loading) return;
                if (_cbEnable.Checked && (Settings.FeishuTableApp.Length == 0 || Settings.FeishuSecretEnc.Length == 0))
                {
                    Status("请先完成第 1、2 步连接");
                    _loading = true; _cbEnable.Checked = false; _loading = false;
                    return;
                }
                Settings.FeishuEnabled = _cbEnable.Checked;
                Settings.Save();
            };
            Label lPoll = new Label();
            lPoll.Text = "轮询间隔"; lPoll.Location = new Point(16, 58); lPoll.AutoSize = true;
            _cboPoll = new ComboBox();
            _cboPoll.DropDownStyle = ComboBoxStyle.DropDownList;
            _cboPoll.Location = new Point(90, 54); _cboPoll.Size = new Size(110, 24);
            _cboPoll.BackColor = P.Dark ? Color.FromArgb(40, 40, 40) : Color.White;
            _cboPoll.ForeColor = P.Text;
            foreach (int m in PollOptions) _cboPoll.Items.Add(m + " 分钟");
            _cboPoll.SelectedIndexChanged += delegate
            {
                if (_loading) return;
                if (_cboPoll.SelectedIndex >= 0) { Settings.FeishuPollMinutes = PollOptions[_cboPoll.SelectedIndex]; Settings.Save(); }
            };
            RoundButton btnSyncNow = NewRb(P, "立即同步", 104, 27, true);
            btnSyncNow.Location = new Point(216, 52);
            btnSyncNow.Click += delegate
            {
                if (Settings.FeishuTableApp.Length == 0) { Status("尚未连接，请先完成第 2 步"); return; }
                btnSyncNow.Enabled = false;
                Status("正在同步…");
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    bool changed, fatal;
                    string msg = FeishuSync.SyncOnce(out changed, out fatal);
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            btnSyncNow.Enabled = true;
                            Status((fatal ? "同步失败：" : "") + msg);
                            LoadFromSettings();
                            if (changed && FeishuSync.ApplyUi != null) { try { FeishuSync.ApplyUi(); } catch { } }
                        });
                    }
                    catch { }
                });
            };
            RoundButton btnOpenDoc = NewRb(P, "打开同步表格", 124, 27, false);
            btnOpenDoc.Location = new Point(328, 52);
            btnOpenDoc.Click += delegate
            {
                if (Settings.FeishuDocUrl.Length == 0) { Status("尚未连接或未获取到表格链接"); return; }
                try { Process.Start(Settings.FeishuDocUrl); }
                catch (Exception ex) { Status("打开失败：" + ex.Message); }
            };
            _lblLast = new Label();
            _lblLast.Location = new Point(16, 90); _lblLast.AutoSize = true;
            g3.Controls.AddRange(new Control[] { _cbEnable, lPoll, _cboPoll, btnSyncNow, btnOpenDoc, _lblLast });
            Controls.Add(g3);

            // 关闭走系统标题栏 × 或 Esc，不再放冗余按钮

            LoadFromSettings();
        }

        // 主题化圆角按钮（primary=强调色主按钮，其余中性描边）
        private static RoundButton NewRb(PanelPalette P, string text, int w, int h, bool primary)
        {
            RoundButton b = new RoundButton();
            b.Text = text;
            b.Size = new Size(w, h);
            b.Primary = primary;
            b.Accent = P.Accent;
            if (primary) b.TextC = Color.White;
            else { b.TextC = P.Text; b.NeutralBg = P.BtnBg; b.NeutralBorder = P.Border; }
            return b;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Close(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void LoadFromSettings()
        {
            _loading = true;
            _tbAppId.Text = Settings.FeishuAppId;
            _tbSecret.Text = "";
            _cbEnable.Checked = Settings.FeishuEnabled;
            int idx = Array.IndexOf(PollOptions, Settings.FeishuPollMinutes);
            _cboPoll.SelectedIndex = idx >= 0 ? idx : 1;
            _lblLast.Text = Settings.FeishuLastSync.Length > 0 ? "上次同步：" + Settings.FeishuLastSync + "（手机端在飞书表格里直接改即可互通）" : "尚未同步";
            _loading = false;
        }

        private void Status(string s)
        {
            if (_lblStatus != null) _lblStatus.Text = s;
        }
    }

    // ============================ 日程管理 / 节假日配置弹窗 ============================

    // U2 结构化编辑：agenda.txt / 节假日覆盖不再让用户手写格式（易错），
    // 改为弹窗内结构化增删改，保存前显示将写入的规范行；纯文本编辑保留为
    // 弹窗内的可选入口。写盘沿用 AgendaStore.WriteFile 的规范格式与
    // CalendarData 覆盖文件格式（ReloadOverrides 即时生效）。

    // 主题化无边框弹窗骨架：圆角、标题栏、×、Esc、拖动（日程/节假日弹窗共用）
    internal abstract class ThemedDialog : Form
    {
        protected readonly PanelPalette P;
        protected float _s;
        private Rectangle _closeRect;
        private bool _closeHot;
        protected Font _fTitle, _fText, _fSub, _fBtn, _fClose;
        private readonly List<Font> _fonts = new List<Font>();

        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        protected ThemedDialog(string title, int w, int h)
        {
            P = PanelPalette.Load();
            Text = title;
            Icon = AppIcon.Shared;          // Alt-Tab 处显示品牌图标（三个结构化弹窗共用）
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            TopMost = true; // 模态只锁设置窗：置顶避免被其他窗口覆盖后找不到
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            _s = 1f;
            try { using (Graphics g = CreateGraphics()) _s = g.DpiX / 96f; } catch { }
            int ww = Scale(w), hh = Scale(h);
            ClientSize = new Size(ww, hh);
            BackColor = P.Back;
            _fTitle = RegFont(new Font("Microsoft YaHei UI", 11F, FontStyle.Bold));
            _fText = RegFont(new Font("Microsoft YaHei UI", 9F));
            _fSub = RegFont(new Font("Microsoft YaHei UI", 8.25F));
            _fBtn = RegFont(new Font("Microsoft YaHei UI", 9F));
            _fClose = RegFont(new Font("Segoe UI", 12F));
            using (GraphicsPath p = UiDraw.RoundedPath(new Rectangle(0, 0, ww, hh), Scale(10)))
                Region = new Region(p);
            _closeRect = new Rectangle(ww - Scale(16) - Scale(32), Scale(8), Scale(32), Scale(32));
        }

        protected int Scale(int v) { return (int)Math.Round(v * _s); }
        protected Font RegFont(Font f) { _fonts.Add(f); return f; }

        // 底部按钮（与设置窗一致的中性/主按钮）
        protected RoundButton NewBtn(string text, int w, bool primary)
        {
            RoundButton b = new RoundButton();
            b.Text = text;
            b.Size = new Size(Scale(w), Scale(30));
            b.Font = _fBtn;
            b.Primary = primary;
            b.Accent = P.Accent;
            if (primary) b.TextC = Color.White;
            else { b.TextC = P.Text; b.NeutralBg = P.BtnBg; b.NeutralBorder = P.Border; }
            return b;
        }

        // 圆角小徽章（类型/休班标签）
        protected void DrawChip(Graphics g, Rectangle r, string text, Color bg, Color fg)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (SolidBrush b = new SolidBrush(bg)) g.FillPath(b, UiDraw.RoundedPath(r, r.Height / 2));
            TextRenderer.DrawText(g, text, _fSub, r, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        // yyyy-MM-dd 日期选择器（杜绝手写日期格式出错）
        protected DateTimePicker MakeDate(DateTime val)
        {
            DateTimePicker d = new DateTimePicker();
            d.Format = DateTimePickerFormat.Custom;
            d.CustomFormat = "yyyy-MM-dd";
            d.Value = val;
            d.Font = _fText;
            d.Size = new Size(Scale(118), Scale(24));
            return d;
        }

        // 文本框外包圆角描边容器（设置窗同款视觉）
        protected Panel NewTextWrap(TextBox tb, int w, int h)
        {
            Panel box = new Panel();
            box.Size = new Size(w, h);
            Color bg = P.Dark ? Color.FromArgb(40, 40, 40) : Color.FromArgb(250, 250, 250);
            Color bd = P.Dark ? Color.FromArgb(72, 72, 72) : Color.FromArgb(216, 216, 216);
            box.Paint += delegate(object s, PaintEventArgs e2)
            {
                Graphics g = e2.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Rectangle rb = new Rectangle(0, 0, box.Width - 1, box.Height - 1);
                using (GraphicsPath p = UiDraw.RoundedPath(rb, 6))
                {
                    using (SolidBrush b = new SolidBrush(bg)) g.FillPath(b, p);
                    using (Pen pen = new Pen(bd)) g.DrawPath(pen, p);
                }
            };
            tb.BorderStyle = BorderStyle.None;
            tb.Font = _fText;
            tb.BackColor = bg;
            tb.ForeColor = P.Text;
            tb.Location = new Point(Scale(10), (h - tb.Height) / 2);
            box.Controls.Add(tb);
            return box;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = UiDraw.RoundedPath(new Rectangle(0, 0, ClientSize.Width - 1, ClientSize.Height - 1), Scale(10)))
            using (Pen pen = new Pen(P.Border))
                g.DrawPath(pen, p);
            TextRenderer.DrawText(g, Text, _fTitle, new Rectangle(Scale(16), 0, ClientSize.Width - Scale(64), Scale(48)), P.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (_closeHot)
                using (SolidBrush b = new SolidBrush(P.Hover))
                    g.FillPath(b, UiDraw.RoundedPath(_closeRect, Scale(6)));
            TextRenderer.DrawText(g, "×", _fClose, _closeRect, _closeHot ? P.Text : P.Sub,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool hot = _closeRect.Contains(e.Location);
            if (hot != _closeHot) { _closeHot = hot; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_closeHot) { _closeHot = false; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (_closeRect.Contains(e.Location)) { Close(); return; }
            if (e.Y < Scale(48))
            {
                // 标题栏拖动（无边框窗）
                ReleaseCapture();
                SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Close(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            foreach (Font f in _fonts) f.Dispose();
            _fonts.Clear();
            base.OnFormClosed(e);
        }
    }

    // 日程管理：全量条目列表（徽章=类型/日期/提前提醒），选中后 编辑/删除。
    // 保存走 AgendaStore.SaveManagerEdits 行级合并（审查 T01/T14）：只替换/删除/
    // 追加被明确改动的行，打开窗口期间外部（MCP/飞书/手编）新增的条目与注释、
    // 无法解析的历史行都原样保留，不再用旧快照重建整文件
    internal sealed class AgendaManagerForm : ThemedDialog
    {
        private Panel _list;
        private ContextMenuStrip _rowMenu;   // 条目右键菜单（编辑/删除）

        // 工作行：OrigLine=打开时的 agenda.txt 原始行（null=本次新增）；
        // Edited=被编辑过；Removed=本次删除（保留行位以便按行提交）
        private sealed class Row
        {
            public string OrigLine;
            public AgendaItem Cur;
            public bool Edited, Removed;
        }

        private List<Row> _rows = new List<Row>();
        private Row _selRow;

        public AgendaManagerForm()
            : base("日程管理", 480, 560)
        {
            ReloadRows();
            // 冲突确认回调（审查 T01）：原始行被外部改动时提示用户决定，不静默覆盖
            AgendaStore._confirmManagerConflict = delegate(List<string> conflicts)
            {
                string names = "";
                foreach (string c in conflicts) { if (names.Length > 0) names += "\n"; names += "· " + c; }
                string msg = "这些日程在本窗口打开期间已被外部修改或删除：\n" + names +
                    "\n\n仍保存时，你的修改将作为新条目追加（不覆盖外部版本）。继续吗？";
                return MessageBox.Show(this, msg, "日程管理", MessageBoxButtons.OKCancel,
                    MessageBoxIcon.Warning) == DialogResult.OK;
            };
            _rowMenu = new ContextMenuStrip();
            ToolStripMenuItem miE = new ToolStripMenuItem("编辑…");
            miE.Font = new Font("Microsoft YaHei UI", 9F);
            miE.Click += delegate { DoEdit(); };
            ToolStripMenuItem miD = new ToolStripMenuItem("删除");
            miD.Font = new Font("Microsoft YaHei UI", 9F);
            miD.Click += delegate { DoDelete(); };
            _rowMenu.Items.Add(miE);
            _rowMenu.Items.Add(miD);
            RebuildList();
            BuildBottom();
        }

        // 从存储层当前状态重建工作行（打开时与每次保存成功后调用——连续保存不丢历史行）
        private void ReloadRows()
        {
            _rows = new List<Row>();
            _selRow = null;
            foreach (AgendaItem it in AgendaStore.AllItems())
                _rows.Add(new Row { OrigLine = it.SourceLine, Cur = it });
        }

        // 关闭时解绑冲突确认回调（避免闭包把已关闭的窗体钉在内存里）
        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            AgendaStore._confirmManagerConflict = null;
            base.OnFormClosed(e);
        }

        private void RebuildList()
        {
            if (_list != null) { Controls.Remove(_list); _list.Dispose(); }
            _list = new DbPanel();
            _list.Location = new Point(Scale(12), Scale(52));
            _list.Size = new Size(ClientSize.Width - Scale(24), ClientSize.Height - Scale(52) - Scale(58));
            _list.AutoScroll = true;
            _list.BackColor = P.Dark ? Color.FromArgb(40, 40, 40) : Color.FromArgb(250, 250, 250);
            Controls.Add(_list);
            _list.BringToFront();
            Color rowBg = _list.BackColor;
            Color rowLine = P.Dark ? Color.FromArgb(60, 60, 60) : Color.FromArgb(224, 224, 224);

            // 读取失败横幅（审查 T02）：为防基于空集覆盖写，禁用增删改并显示原因
            if (AgendaStore.LoadError != null && _rows.Count == 0)
            {
                Label errL = new Label();
                errL.Text = "日程文件读取失败：" + AgendaStore.LoadError + "\n为防数据丢失已禁用修改，请排除占用后重开本窗口。";
                errL.Font = _fSub;
                errL.ForeColor = P.Red;
                errL.BackColor = rowBg;
                errL.AutoSize = false;
                errL.Size = new Size(_list.ClientSize.Width - Scale(24), Scale(72));
                errL.Location = new Point(Scale(16), Scale(16));
                _list.Controls.Add(errL);
            }

            int shown = 0;
            for (int i = 0; i < _rows.Count; i++)
            {
                Row r = _rows[i];
                if (r.Removed) continue;
                AgendaItem it = r.Cur;
                Panel row = new DbPanel();
                row.Size = new Size(_list.ClientSize.Width - Scale(24), Scale(46));
                row.Location = new Point(Scale(10), Scale(8) + shown * Scale(50));
                row.BackColor = rowBg;
                row.Cursor = Cursors.Hand;
                row.Paint += delegate(object s2, PaintEventArgs e2)
                {
                    Graphics g = e2.Graphics;
                    if (r == _selRow) // 选中态绘制时动态读取，选中只 Invalidate 不重建列表（双击才有效）
                        using (SolidBrush b = new SolidBrush(P.SelBg))
                            g.FillPath(b, UiDraw.RoundedPath(new Rectangle(0, 0, row.Width - 1, row.Height - 1), Scale(6)));
                    using (Pen pen = new Pen(rowLine))
                        g.DrawLine(pen, Scale(8), row.Height - 1, row.Width - Scale(8), row.Height - 1);
                    PaintRow(g, it);
                };
                row.Click += delegate { if (_selRow != r) { _selRow = r; _list.Invalidate(); } };
                row.DoubleClick += delegate { DoEdit(); };
                row.MouseClick += delegate(object s3, MouseEventArgs me)
                {
                    if (me.Button != MouseButtons.Right) return;
                    _selRow = r; // 右键即选中，菜单对准该条目
                    _list.Invalidate();
                    _rowMenu.Show(this, PointToClient(Cursor.Position));
                };
                _list.Controls.Add(row);
                shown++;
            }
            if (shown == 0 && AgendaStore.LoadError == null)
            {
                Label empty = new Label();
                empty.Text = "暂无日程，点下方「添加…」新建";
                empty.Font = _fSub;
                empty.ForeColor = P.Sub;
                empty.BackColor = rowBg;
                empty.AutoSize = true;
                empty.Location = new Point(Scale(16), Scale(16));
                _list.Controls.Add(empty);
            }
            Label tail = new Label();
            tail.Size = new Size(1, Scale(12));
            tail.Location = new Point(0, Scale(8) + shown * Scale(50));
            _list.Controls.Add(tail);
        }

        // 行内容：徽章（类型）+ 日期区间（+提前 N 天）｜内容（可带 HH:mm）
        private void PaintRow(Graphics g, AgendaItem it)
        {
            string chip = ChipText(it);
            Color baseC = ChipColor(it);
            Color chipBg = PanelPalette.Blend(_list.BackColor, baseC, P.Dark ? 0.35f : 0.18f);
            int cw = TextRenderer.MeasureText(chip, _fSub).Width + Scale(16);
            DrawChip(g, new Rectangle(Scale(8), Scale(6), cw, Scale(18)), chip, chipBg, baseC);
            string meta = DateText(it) + (it.AdvanceDays > 0 ? "　提前 " + it.AdvanceDays + " 天" : "");
            Rectangle rMeta = new Rectangle(Scale(8) + cw + Scale(8), 0, rowWidth() - cw - Scale(16), Scale(30));
            TextRenderer.DrawText(g, meta, _fText, rMeta, P.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            string body = (it.Time != null ? it.Time + "　" : "") + it.Text;
            Rectangle rBody = new Rectangle(Scale(8), Scale(27), rowWidth() - Scale(16), Scale(16));
            TextRenderer.DrawText(g, body, _fText, rBody, P.Sub,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        private int rowWidth() { return _list.ClientSize.Width - Scale(24); }

        private static string ChipText(AgendaItem it)
        {
            if (it.Countdown) return "倒数";
            if (it.LunarMonth > 0) return "农历";
            if (it.SolarMonth > 0) return "每年";
            return it.EndDate > it.Date ? "跨天" : "日程";
        }

        private Color ChipColor(AgendaItem it)
        {
            if (it.Countdown) return P.Accent;
            if (it.LunarMonth > 0) return P.Red;
            if (it.SolarMonth > 0) return P.Good;
            return P.Blue;
        }

        private static string DateText(AgendaItem it)
        {
            if (it.Countdown) return AgendaStore.ItDate(it.Date);
            if (it.LunarMonth > 0) return "农历 " + it.LunarMonth.ToString("00", CultureInfo.InvariantCulture) + "-" + it.LunarDay.ToString("00", CultureInfo.InvariantCulture);
            if (it.SolarMonth > 0) return "每年 " + it.SolarMonth.ToString("00", CultureInfo.InvariantCulture) + "-" + it.SolarDay.ToString("00", CultureInfo.InvariantCulture);
            if (it.EndDate > it.Date) return AgendaStore.ItDate(it.Date) + " ~ " + AgendaStore.ItDate(it.EndDate);
            return AgendaStore.ItDate(it.Date);
        }

        private void BuildBottom()
        {
            int by = ClientSize.Height - Scale(44);
            RoundButton add = NewBtn("添加…", 84, false);
            add.Location = new Point(Scale(12), by);
            add.Click += delegate
            {
                if (GuardLoadError()) return;
                AgendaEditForm f = new AgendaEditForm(null);
                if (f.ShowDialog(this) == DialogResult.OK && f.Result != null)
                {
                    Row r = new Row { Cur = f.Result }; // 新增行：OrigLine=null，保存时追加
                    _rows.Add(r);
                    _selRow = r;
                    Persist();
                }
            };
            Controls.Add(add);

            RoundButton edit = NewBtn("编辑…", 84, false);
            edit.Location = new Point(Scale(104), by);
            edit.Click += delegate { DoEdit(); };
            Controls.Add(edit);

            RoundButton del = NewBtn("删除", 72, false);
            del.Location = new Point(Scale(196), by);
            del.Click += delegate { DoDelete(); };
            Controls.Add(del);

            RoundButton txt = NewBtn("文本编辑…", 96, false);
            txt.Location = new Point(Scale(276), by);
            txt.Click += delegate
            {
                AgendaStore.EnsureFile();
                try
                {
                    Process.Start("notepad.exe", AgendaStore.FilePath);
                    Close(); // 文本改动不在本窗跟踪，关闭后重新打开即见最新
                }
                catch (Exception ex) { MessageBox.Show("打开文本失败：" + ex.Message, "日程管理"); }
            };
            Controls.Add(txt);
            // 关闭走右上角 × 或 Esc，不再放冗余按钮
        }

        // 读取失败时禁用写操作（审查 T02）：防把读失败当成空列表去覆盖文件
        private bool GuardLoadError()
        {
            if (AgendaStore.LoadError == null || _rows.Count > 0) return false;
            MessageBox.Show("日程文件读取失败（" + AgendaStore.LoadError + "），为防数据丢失已暂停修改。", "日程管理");
            return true;
        }

        private void DoEdit()
        {
            if (GuardLoadError()) return;
            if (_selRow == null) { MessageBox.Show("先在列表中选中一条日程（双击可直接编辑）。", "日程管理"); return; }
            AgendaEditForm f = new AgendaEditForm(_selRow.Cur);
            if (f.ShowDialog(this) == DialogResult.OK && f.Result != null)
            {
                _selRow.Cur = f.Result;
                _selRow.Edited = true;
                Persist();
            }
        }

        private void DoDelete()
        {
            if (GuardLoadError()) return;
            if (_selRow == null) { MessageBox.Show("先在列表中选中一条日程。", "日程管理"); return; }
            if (MessageBox.Show("删除选中的日程「" + _selRow.Cur.Text + "」？", "日程管理",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            _selRow.Removed = true; // 行级提交（OrigLine!=null 时按行删除；本次新增的行直接无痕迹）
            _selRow = null;
            Persist();
        }

        // 行级合并保存（审查 T01/T14）+ 推送飞书；成功后从磁盘重载工作行，
        // 注释与无法解析的历史行由合并不动它们来保证（不再"附回后清空"）
        private void Persist()
        {
            List<AgendaStore.ManagerEdit> edits = new List<AgendaStore.ManagerEdit>();
            foreach (Row r in _rows)
            {
                if (r.OrigLine == null)
                {
                    if (!r.Removed) edits.Add(new AgendaStore.ManagerEdit { OrigLine = null, Item = r.Cur });
                    continue; // 本次新增又被删除 = 不留痕迹
                }
                if (r.Removed) edits.Add(new AgendaStore.ManagerEdit { OrigLine = r.OrigLine, Item = null });
                else if (r.Edited) edits.Add(new AgendaStore.ManagerEdit { OrigLine = r.OrigLine, Item = r.Cur });
            }
            if (edits.Count > 0)
            {
                string err = AgendaStore.SaveManagerEdits(edits);
                if (err != null) { MessageBox.Show(err, "日程管理"); return; }
                FeishuSync.PushSoon();
            }
            ReloadRows();
            RebuildList();
        }
    }

    // 单条日程编辑（日程管理弹窗调起）：结构化字段 + 保存行预览，杜绝手写格式出错
    internal sealed class AgendaEditForm : ThemedDialog
    {
        private static readonly string[] KindNames = { "一次性日程", "跨天日程", "每年公历", "每年农历", "倒数日" };

        private ComboBox _cboKind;
        private DateTimePicker _d1, _d2;
        private NumericUpDown _nudSM, _nudSD, _nudLM, _nudLD, _nudAdv;
        private CheckBox _cbTime;
        private DateTimePicker _dTime;
        private TextBox _tbText;
        private Label _lblD1, _lblD2, _preview;
        private Panel _dyn;
        public AgendaItem Result;    // 保存成功时的条目

        public AgendaEditForm(AgendaItem src)
            : base(src == null ? "添加日程" : "编辑日程", 420, 390)
        {
            int padL = Scale(20), padR = Scale(20);
            int y = Scale(54);

            // 类型
            Label l1 = FieldLabel(padL, y, "类型");
            _cboKind = new ComboBox();
            _cboKind.DropDownStyle = ComboBoxStyle.DropDownList;
            _cboKind.Font = _fText;
            _cboKind.Size = new Size(Scale(160), Scale(24));
            _cboKind.Location = new Point(ClientSize.Width - padR - Scale(160), y - Scale(3));
            foreach (string s in KindNames) _cboKind.Items.Add(s);
            _cboKind.SelectedIndexChanged += delegate { SyncKind(); UpdatePreview(); };
            Controls.Add(_cboKind);
            y += Scale(40);

            // 提前提醒（N 天前弹提醒，0=不提前；对 一次性/跨天/每年公历/每年农历/倒数 生效——
            // 农历按当年实际发生日换算，见 AdvanceDue 的 TryNextLunarOccurrence）
            Label lAdv = FieldLabel(padL, y, "提前提醒");
            _nudAdv = new NumericUpDown();
            _nudAdv.Minimum = 0;
            _nudAdv.Maximum = 99;
            _nudAdv.Font = _fText;
            _nudAdv.Size = new Size(Scale(56), Scale(24));
            _nudAdv.Location = new Point(ClientSize.Width - padR - Scale(160), y - Scale(4));
            _nudAdv.Value = src != null && src.AdvanceDays > 0 ? src.AdvanceDays : 0;
            _nudAdv.ValueChanged += delegate { UpdatePreview(); };
            Controls.Add(_nudAdv);
            Label lAdv2 = new Label();
            lAdv2.Text = "天（0 = 不提前）";
            lAdv2.Font = _fSub;
            lAdv2.ForeColor = P.Sub;
            lAdv2.BackColor = P.Back;
            lAdv2.AutoSize = true;
            lAdv2.Location = new Point(ClientSize.Width - padR - Scale(160) + Scale(64), y + Scale(2));
            Controls.Add(lAdv2);
            y += Scale(40);

            // 日期 / 月日 动态区（随类型切换显隐与文案）
            _dyn = new DbPanel();
            _dyn.Size = new Size(ClientSize.Width - padL - padR, Scale(34));
            _dyn.Location = new Point(padL, y);
            _dyn.BackColor = P.Back;
            Controls.Add(_dyn);
            _lblD1 = new Label();
            _lblD1.Font = _fText;
            _lblD1.ForeColor = P.Text;
            _lblD1.BackColor = P.Back;
            _lblD1.AutoSize = true;
            _lblD1.Location = new Point(0, Scale(7));
            _dyn.Controls.Add(_lblD1);
            _d1 = MakeDate(SrcDate(src));
            _d1.Location = new Point(Scale(96), Scale(3));
            _d1.ValueChanged += delegate { UpdatePreview(); };
            _dyn.Controls.Add(_d1);
            _lblD2 = new Label();
            _lblD2.Text = "结束";
            _lblD2.Font = _fText;
            _lblD2.ForeColor = P.Text;
            _lblD2.BackColor = P.Back;
            _lblD2.AutoSize = true;
            _lblD2.Location = new Point(Scale(226), Scale(7));
            _dyn.Controls.Add(_lblD2);
            _d2 = MakeDate(src != null && src.EndDate > src.Date ? src.EndDate : DateTime.Today.AddDays(1));
            _d2.Location = new Point(Scale(266), Scale(3));
            _d2.Size = new Size(Scale(114), Scale(24));
            _d2.ValueChanged += delegate { UpdatePreview(); };
            _dyn.Controls.Add(_d2);
            _nudSM = MakeNud(1, 12, src != null && src.SolarMonth > 0 ? src.SolarMonth : 1, Scale(96), delegate { UpdatePreview(); });
            _dyn.Controls.Add(_nudSM);
            _nudSD = MakeNud(1, 31, src != null && src.SolarDay > 0 ? src.SolarDay : 1, Scale(160), delegate { UpdatePreview(); });
            _dyn.Controls.Add(_nudSD);
            _nudLM = MakeNud(1, 12, src != null && src.LunarMonth > 0 ? src.LunarMonth : 1, Scale(96), delegate { UpdatePreview(); });
            _dyn.Controls.Add(_nudLM);
            _nudLD = MakeNud(1, 30, src != null && src.LunarDay > 0 ? src.LunarDay : 1, Scale(160), delegate { UpdatePreview(); });
            _dyn.Controls.Add(_nudLD);
            y += Scale(40);

            // 时间（勾选「定时提醒」后用选择器挑时:分，避免手写格式出错）
            Label lt = FieldLabel(padL, y, "时间");
            _cbTime = new CheckBox();
            _cbTime.Text = "定时提醒";
            _cbTime.Font = _fText;
            _cbTime.ForeColor = P.Text;
            _cbTime.BackColor = P.Back;
            _cbTime.AutoSize = true;
            _cbTime.Location = new Point(ClientSize.Width - padR - Scale(160), y - Scale(2));
            Controls.Add(_cbTime);
            _dTime = new DateTimePicker();
            _dTime.Format = DateTimePickerFormat.Custom;
            _dTime.CustomFormat = "HH:mm";
            _dTime.ShowUpDown = true;
            _dTime.Font = _fText;
            _dTime.Size = new Size(Scale(76), Scale(24));
            _dTime.Location = new Point(ClientSize.Width - padR - Scale(72), y - Scale(3));
            _dTime.Enabled = false;
            _dTime.ValueChanged += delegate { UpdatePreview(); };
            Controls.Add(_dTime);
            _cbTime.CheckedChanged += delegate { _dTime.Enabled = _cbTime.Checked; UpdatePreview(); };
            if (src != null && src.Time != null)
            {
                int hh, mm;
                string[] tt = src.Time.Split(':');
                if (tt.Length == 2 && int.TryParse(tt[0], out hh) && int.TryParse(tt[1], out mm))
                {
                    _dTime.Value = DateTime.Today.AddHours(hh).AddMinutes(mm);
                    _cbTime.Checked = true; // 触发启用 + 预览
                }
            }
            y += Scale(40);

            // 内容（整行）
            Label lc = new Label();
            lc.Text = "内容";
            lc.Font = _fText;
            lc.ForeColor = P.Text;
            lc.BackColor = P.Back;
            lc.AutoSize = true;
            lc.Location = new Point(padL, y);
            Controls.Add(lc);
            y += Scale(22);
            _tbText = new TextBox();
            if (src != null) _tbText.Text = src.Text;
            Panel box = NewTextWrap(_tbText, ClientSize.Width - padL - padR, Scale(46));
            box.Location = new Point(padL, y);
            Controls.Add(box);
            _tbText.TextChanged += delegate { UpdatePreview(); };
            y += Scale(56);

            // 保存预览：将写入的规范行（用户无需记格式）
            _preview = new Label();
            _preview.Font = _fSub;
            _preview.ForeColor = P.Blue;
            _preview.BackColor = P.Back;
            _preview.AutoSize = false;
            _preview.Size = new Size(ClientSize.Width - padL - padR, Scale(18));
            _preview.Location = new Point(padL, y);
            Controls.Add(_preview);

            // 保存 / 取消
            RoundButton cancel = NewBtn("取消", 72, false);
            cancel.Location = new Point(ClientSize.Width - padR - Scale(80), ClientSize.Height - Scale(44));
            cancel.Click += delegate { Close(); };
            Controls.Add(cancel);
            RoundButton ok = NewBtn("保存", 80, true);
            ok.Location = new Point(ClientSize.Width - padR - Scale(168), ClientSize.Height - Scale(44));
            ok.Click += delegate { Save(); };
            Controls.Add(ok);

            _cboKind.SelectedIndex = KindIndexOf(src); // 触发 SyncKind + UpdatePreview
            UpdatePreview();
        }

        private Label FieldLabel(int x, int y, string text)
        {
            Label l = new Label();
            l.Text = text;
            l.Font = _fText;
            l.ForeColor = P.Text;
            l.BackColor = P.Back;
            l.AutoSize = true;
            l.Location = new Point(x, y);
            Controls.Add(l);
            return l;
        }

        private NumericUpDown MakeNud(int min, int max, int val, int x, EventHandler changed)
        {
            NumericUpDown n = new NumericUpDown();
            n.Minimum = min;
            n.Maximum = max;
            n.Value = val;
            n.Font = _fText;
            n.Size = new Size(Scale(56), Scale(24));
            n.Location = new Point(x, Scale(3));
            n.ValueChanged += delegate { changed(this, EventArgs.Empty); };
            return n;
        }

        private static DateTime SrcDate(AgendaItem src)
        {
            // 审查 R05：每年/农历条目的 Date 是占位（0001-01-01），直接赋给
            // DateTimePicker.Value 会在构造阶段抛超出 MinDate 异常——整个编辑窗打不开。
            // 钳到控件支持范围，取"今天"作为此类条目的默认基准日
            DateTime d = src != null && src.Date != DateTime.MinValue ? src.Date : DateTime.Today;
            if (d < DateTimePicker.MinimumDateTime || d > DateTimePicker.MaximumDateTime) d = DateTime.Today;
            return d;
        }

        private static int KindIndexOf(AgendaItem src)
        {
            if (src == null) return 0;
            if (src.Countdown) return 4;
            if (src.LunarMonth > 0) return 3;
            if (src.SolarMonth > 0) return 2;
            return src.EndDate > src.Date ? 1 : 0;
        }

        private void SyncKind()
        {
            if (_dyn == null || _lblD1 == null) return;
            int k = _cboKind.SelectedIndex;
            if (k < 0) k = 0;
            bool multi = k == 1, solar = k == 2, lunar = k == 3;
            _lblD1.Text = multi ? "开始" : (k == 4 ? "目标日" : (solar || lunar ? "月 / 日" : "日期"));
            _d1.Visible = !solar && !lunar;
            _lblD2.Visible = multi;
            _d2.Visible = multi;
            _nudSM.Visible = solar;
            _nudSD.Visible = solar;
            _nudLM.Visible = lunar;
            _nudLD.Visible = lunar;
        }

        // 从当前字段构建条目；不完整/非法时返回 null 并给出错误文案（保存前预览共用）
        private AgendaItem TryBuild(out string err)
        {
            err = null;
            if (_tbText == null) return null;
            string text = _tbText.Text.Trim();
            if (text.Length == 0) { err = "内容不能为空。"; return null; }
            string time = _cbTime.Checked ? _dTime.Value.ToString("HH:mm") : null;
            AgendaItem it = new AgendaItem();
            it.AdvanceDays = (int)_nudAdv.Value;
            int k = _cboKind.SelectedIndex;
            if (k < 0) k = 0;
            if (k == 0)
            {
                it.Date = _d1.Value.Date;
            }
            else if (k == 1)
            {
                it.Date = _d1.Value.Date;
                it.EndDate = _d2.Value.Date;
                if (it.EndDate < it.Date) { err = "结束日期早于开始日期。"; return null; }
            }
            else if (k == 2)
            {
                it.SolarMonth = (int)_nudSM.Value;
                it.SolarDay = (int)_nudSD.Value;
                // 审查 R06：表单与解析器共用同一月日规则——此前 02-31 能保存成功，
                // 重新加载时被 ParseLine 拒绝，条目"凭空消失"。02-29 按约定合法（闰年生效）
                if (it.SolarDay > DateTime.DaysInMonth(2000, it.SolarMonth))
                { err = "公历 " + it.SolarMonth.ToString("00", CultureInfo.InvariantCulture) + " 月没有 "
                    + it.SolarDay.ToString("00", CultureInfo.InvariantCulture) + " 日（02-29 闰年生效）。"; return null; }
            }
            else if (k == 3)
            {
                it.LunarMonth = (int)_nudLM.Value;
                it.LunarDay = (int)_nudLD.Value;
                // 农历大月 30、小月 29：三十并非每月都有，允许录入（当年不存在则农历
                // 换算自动顺延说明见 AdvanceDue），但 1~30 范围外的组合不产生
                if (it.LunarDay < 1 || it.LunarDay > 30) { err = "农历日需在 1~30。"; return null; }
            }
            else
            {
                it.Countdown = true;
                it.Date = _d1.Value.Date;
            }
            it.Time = time;
            it.Text = text;
            return it;
        }

        private void UpdatePreview()
        {
            if (_preview == null) return;
            string err;
            AgendaItem it = TryBuild(out err);
            _preview.Text = it != null ? "保存后将写入：" + AgendaStore.BuildLine(it) : err;
        }

        private void Save()
        {
            string err;
            AgendaItem it = TryBuild(out err);
            if (it == null) { MessageBox.Show(err, Text); return; }
            Result = it;
            DialogResult = DialogResult.OK;
        }
    }

    // 节假日配置条目（月历点选式编辑，展开为单日；写入时按日期排序）
    internal class HolidayOverrideEntry
    {
        public bool Work;       // true=班 false=休
        public DateTime Start, End;
    }

    // 节假日配置：月历点选式编辑——顶部选画笔（休/班/清除），点日历格即标记、同标再点取消；
    // 下方为只读汇总（连续同标合并显示）。写盘沿用 OverrideFilePath 规范格式（逐日一行），
    // ReloadOverrides 即时生效
    internal sealed class HolidayOverrideForm : ThemedDialog
    {
        private static readonly string Header =
            "# 节假日自定义配置（每年国务院公布调休安排后，在此补充即可）\r\n" +
            "# 内置规则已自动标注法定假日（元旦/春节/清明/五一/端午/中秋/国庆），无需在此重复。\r\n" +
            "# 格式：每行一条，以 休 或 班 开头，后跟日期，可带结束日期表示范围：\r\n" +
            "#   休 2026-10-01 2026-10-08\r\n" +
            "#   班 2026-09-27\r\n";

        private Panel _top;             // ‹ 年月 › + 画笔 chips（自绘）
        private Panel _cal;             // 月历编辑区（自绘）
        private Panel _list;            // 只读汇总（连续同标合并显示）
        private List<HolidayOverrideEntry> _items = new List<HolidayOverrideEntry>();
        private List<string> _extra = new List<string>();   // 无法解析的历史行（保存时附回末尾）
        private DateTime _viewMonth;    // 月历当前月（该月 1 号）
        private int _brush;             // 画笔：0=标休 1=标班 2=清除
        private int _hotCell = -1;      // 月历悬停格（0..41，-1 无）
        private int _hotTool = -1;      // 顶栏悬停：0..2=画笔 3=‹ 4=›

        private static readonly string[] WeekNames = { "一", "二", "三", "四", "五", "六", "日" };

        public HolidayOverrideForm()
            : base("节假日配置", 560, 640)
        {
            _viewMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            LoadFile();
            BuildForm();
            RebuildList();
        }

        private void LoadFile()
        {
            try
            {
                CalendarData.EnsureOverrideFile();
                foreach (string raw in File.ReadAllLines(CalendarData.OverrideFilePath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    HolidayOverrideEntry en = ParseEntry(line);
                    if (en != null)
                    {
                        // 区间展开为逐日（点选编辑的最小粒度是「天」；写盘时逐日一行）
                        for (DateTime d = en.Start; d <= en.End; d = d.AddDays(1))
                            _items.Add(new HolidayOverrideEntry { Work = en.Work, Start = d.Date, End = d.Date });
                    }
                    else _extra.Add(line);
                }
            }
            catch { }
        }

        // 与 CalendarData.LoadOverrides 同规则：休/班 + 起始 [结束]（范围 ≤ 60 天）
        private static HolidayOverrideEntry ParseEntry(string line)
        {
            string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return null;
            bool work = parts[0] == "班";
            bool rest = parts[0] == "休";
            if (!work && !rest) return null;
            DateTime start, end;
            if (!DateTime.TryParse(parts[1], out start)) return null;
            end = parts.Length >= 3 && DateTime.TryParse(parts[2], out end) ? end : start;
            if (end < start || (end - start).TotalDays > 60) return null;
            HolidayOverrideEntry en = new HolidayOverrideEntry();
            en.Work = work;
            en.Start = start.Date;
            en.End = end.Date;
            return en;
        }

        private HolidayOverrideEntry EntryAt(DateTime d)
        {
            return _items.Find(delegate(HolidayOverrideEntry e) { return e.Start == d.Date; });
        }

        // ---------- 布局 ----------

        private void BuildForm()
        {
            _top = new DbPanel();
            _top.Location = new Point(Scale(12), Scale(52));
            _top.Size = new Size(ClientSize.Width - Scale(24), Scale(36));
            _top.BackColor = P.Back;
            _top.Cursor = Cursors.Hand;
            _top.Paint += TopPaint;
            _top.MouseMove += TopMove;
            _top.MouseLeave += delegate { if (_hotTool != -1) { _hotTool = -1; _top.Invalidate(); } };
            _top.MouseClick += TopClick;
            Controls.Add(_top);

            _cal = new DbPanel();
            _cal.Location = new Point(Scale(12), Scale(96));
            _cal.Size = new Size(ClientSize.Width - Scale(24), Scale(300));
            _cal.BackColor = P.Dark ? Color.FromArgb(40, 40, 40) : Color.FromArgb(250, 250, 250);
            _cal.Cursor = Cursors.Hand;
            _cal.Paint += CalPaint;
            _cal.MouseMove += CalMove;
            _cal.MouseLeave += delegate { if (_hotCell != -1) { _hotCell = -1; _cal.Invalidate(); } };
            _cal.MouseClick += CalClick;
            Controls.Add(_cal);

            _list = new DbPanel();
            _list.Location = new Point(Scale(12), Scale(404));
            _list.Size = new Size(ClientSize.Width - Scale(24), ClientSize.Height - Scale(404) - Scale(48));
            _list.AutoScroll = true;
            _list.BackColor = P.Back;
            Controls.Add(_list);

            int by = ClientSize.Height - Scale(44);
            RoundButton txt = NewBtn("文本编辑…", 96, false);
            txt.Location = new Point(Scale(16), by);
            txt.Click += delegate
            {
                CalendarData.EnsureOverrideFile();
                try
                {
                    Process.Start("notepad.exe", CalendarData.OverrideFilePath);
                    Close(); // 文本改动不在本窗跟踪，关闭后重新打开即见最新
                }
                catch (Exception ex) { MessageBox.Show("打开文本失败：" + ex.Message, Text); }
            };
            Controls.Add(txt);
            Label tip = new Label();
            tip.Text = "选好画笔后在月历上点日期标记，再点一次取消；关闭走右上角 × 或 Esc";
            tip.Font = _fSub;
            tip.ForeColor = P.Sub;
            tip.BackColor = P.Back;
            tip.AutoSize = true;
            tip.Location = new Point(Scale(122), by + Scale(8));
            Controls.Add(tip);
        }

        // ---------- 顶栏：翻月 + 画笔 ----------

        private Rectangle TopPrev() { return new Rectangle(Scale(8), Scale(2), Scale(32), Scale(32)); }
        private Rectangle TopNext() { return new Rectangle(Scale(96), Scale(2), Scale(32), Scale(32)); }
        private Rectangle TopTitle() { return new Rectangle(Scale(44), 0, Scale(120), _top.Height); }

        private Rectangle TopChip(int i)   // 0=休 1=班 2=清除（右侧从右往左排）
        {
            int x = _top.Width - Scale(8);
            x -= Scale(56);
            if (i == 2) return new Rectangle(x, Scale(4), Scale(56), Scale(28));
            x -= Scale(6) + Scale(44);
            if (i == 1) return new Rectangle(x, Scale(4), Scale(44), Scale(28));
            x -= Scale(6) + Scale(44);
            return new Rectangle(x, Scale(4), Scale(44), Scale(28));
        }

        private void TopPaint(object s, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (_hotTool == 3)
                using (SolidBrush b = new SolidBrush(P.Hover))
                    g.FillPath(b, UiDraw.RoundedPath(TopPrev(), Scale(6)));
            if (_hotTool == 4)
                using (SolidBrush b = new SolidBrush(P.Hover))
                    g.FillPath(b, UiDraw.RoundedPath(TopNext(), Scale(6)));
            TextRenderer.DrawText(g, "‹", _fClose, TopPrev(), P.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, "›", _fClose, TopNext(), P.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, _viewMonth.ToString("yyyy年M月"), _fTitle, TopTitle(), P.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            string[] names = { "休", "班", "清除" };
            for (int i = 0; i < 3; i++)
            {
                Rectangle r = TopChip(i);
                bool sel = _brush == i;
                Color bg, fg;
                if (sel)
                {
                    bg = i == 0 ? P.RestFg : i == 1 ? P.WorkFg : P.Sub;
                    fg = Color.White;
                }
                else
                {
                    bg = _hotTool == i ? PanelPalette.Blend(P.BtnBg, P.Text, 0.12f) : P.BtnBg;
                    fg = P.Text;
                }
                DrawChip(g, r, names[i], bg, fg);
            }
        }

        private void TopMove(object s, MouseEventArgs e)
        {
            int hot = -1;
            for (int i = 0; i < 3; i++)
                if (TopChip(i).Contains(e.Location)) { hot = i; break; }
            if (hot == -1 && TopPrev().Contains(e.Location)) hot = 3;
            if (hot == -1 && TopNext().Contains(e.Location)) hot = 4;
            if (hot != _hotTool) { _hotTool = hot; _top.Invalidate(); }
        }

        private void TopClick(object s, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            for (int i = 0; i < 3; i++)
                if (TopChip(i).Contains(e.Location)) { _brush = i; _top.Invalidate(); return; }
            if (TopPrev().Contains(e.Location)) { _viewMonth = _viewMonth.AddMonths(-1); _cal.Invalidate(); return; }
            if (TopNext().Contains(e.Location)) { _viewMonth = _viewMonth.AddMonths(1); _cal.Invalidate(); return; }
        }

        // ---------- 月历编辑区 ----------

        private int CalCellW() { return (_cal.Width - Scale(16)) / 7; }

        private Rectangle CalCell(int i)
        {
            int col = i % 7, row = i / 7;
            return new Rectangle(Scale(8) + col * CalCellW(), Scale(22) + row * Scale(46), CalCellW() - Scale(4), Scale(44));
        }

        private DateTime CellDate(int i)
        {
            DateTime first = new DateTime(_viewMonth.Year, _viewMonth.Month, 1);
            int offset = ((int)first.DayOfWeek + 6) % 7; // 周一=0
            return first.AddDays(i - offset);
        }

        private void CalPaint(object s, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int c = 0; c < 7; c++)
            {
                Rectangle hr = new Rectangle(Scale(8) + c * CalCellW(), Scale(2), CalCellW() - Scale(4), Scale(16));
                TextRenderer.DrawText(g, WeekNames[c], _fSub, hr, P.Sub,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            DateTime today = DateTime.Today;
            for (int i = 0; i < 42; i++)
            {
                Rectangle r = CalCell(i);
                DateTime d = CellDate(i);
                if (d.Month != _viewMonth.Month) continue;
                bool todayCell = d == today;
                if (i == _hotCell && !todayCell)
                    using (SolidBrush b = new SolidBrush(P.Hover))
                        g.FillPath(b, UiDraw.RoundedPath(r, Scale(6)));
                if (todayCell)
                    using (SolidBrush b = new SolidBrush(P.SelBg))
                        g.FillPath(b, UiDraw.RoundedPath(r, Scale(6)));
                Rectangle rNum = new Rectangle(r.X, r.Y + Scale(3), r.Width, Scale(18));
                bool weekend = i % 7 >= 5;
                TextRenderer.DrawText(g, d.Day.ToString(), _fText, rNum, weekend ? P.Red : P.Text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.Top);
                HolidayOverrideEntry en = EntryAt(d);
                if (en != null)
                {
                    int bw = Scale(34);
                    DrawChip(g, new Rectangle(r.X + (r.Width - bw) / 2, r.Bottom - Scale(19), bw, Scale(15)),
                        en.Work ? "班" : "休", en.Work ? P.WorkBg : P.RestBg, en.Work ? P.WorkFg : P.RestFg);
                }
                if (todayCell)
                    using (Pen pen = new Pen(P.Accent))
                        g.DrawPath(pen, UiDraw.RoundedPath(r, Scale(6)));
            }
        }

        private void CalMove(object s, MouseEventArgs e)
        {
            int hot = -1;
            for (int i = 0; i < 42; i++)
                if (CalCell(i).Contains(e.Location) && CellDate(i).Month == _viewMonth.Month) { hot = i; break; }
            if (hot != _hotCell) { _hotCell = hot; _cal.Invalidate(); }
        }

        private void CalClick(object s, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            for (int i = 0; i < 42; i++)
                if (CalCell(i).Contains(e.Location))
                {
                    DateTime d = CellDate(i);
                    if (d.Month == _viewMonth.Month) ApplyBrush(d);
                    return;
                }
        }

        // 画笔应用：点格标休/班，同标再点一次取消，「清除」擦除
        private void ApplyBrush(DateTime d)
        {
            HolidayOverrideEntry en = EntryAt(d);
            if (_brush == 2)
            {
                if (en == null) return;
                _items.Remove(en);
            }
            else if (en == null)
            {
                _items.Add(new HolidayOverrideEntry { Work = _brush == 1, Start = d, End = d });
            }
            else if (en.Work == (_brush == 1))
            {
                _items.Remove(en);
            }
            else
            {
                en.Work = _brush == 1;
            }
            Persist();
        }

        // ---------- 只读汇总（连续同标合并显示） ----------

        private void RebuildList()
        {
            if (_list != null) { Controls.Remove(_list); _list.Dispose(); }
            _list = new DbPanel();
            _list.Location = new Point(Scale(12), Scale(404));
            _list.Size = new Size(ClientSize.Width - Scale(24), ClientSize.Height - Scale(404) - Scale(48));
            _list.AutoScroll = true;
            _list.BackColor = P.Back;
            Controls.Add(_list);
            _list.BringToFront();
            _items.Sort(delegate(HolidayOverrideEntry a, HolidayOverrideEntry b) { return a.Start.CompareTo(b.Start); });
            Color rowLine = P.Dark ? Color.FromArgb(60, 60, 60) : Color.FromArgb(224, 224, 224);
            int y = Scale(6);
            int idx = 0;
            while (idx < _items.Count)
            {
                HolidayOverrideEntry first = _items[idx];
                DateTime end = first.End;
                int cnt = 1, j = idx + 1;
                while (j < _items.Count && _items[j].Work == first.Work && _items[j].Start == end.AddDays(1))
                {
                    end = _items[j].End;
                    cnt++;
                    j++;
                }
                Panel row = new DbPanel();
                row.Size = new Size(_list.ClientSize.Width - Scale(24), Scale(30));
                row.Location = new Point(Scale(10), y);
                row.BackColor = _list.BackColor;
                HolidayOverrideEntry capFirst = first;
                DateTime capEnd = end;
                int capCnt = cnt;
                row.Paint += delegate(object s2, PaintEventArgs e2)
                {
                    Graphics g = e2.Graphics;
                    DrawChip(g, new Rectangle(Scale(8), Scale(6), Scale(34), Scale(18)),
                        capFirst.Work ? "班" : "休", capFirst.Work ? P.WorkBg : P.RestBg, capFirst.Work ? P.WorkFg : P.RestFg);
                    string meta = capFirst.Start.ToString("yyyy-MM-dd")
                        + (capCnt > 1 ? " ~ " + capEnd.ToString("yyyy-MM-dd") : "")
                        + "（" + capCnt + " 天）";
                    TextRenderer.DrawText(g, meta, _fText,
                        new Rectangle(Scale(8) + Scale(44), 0, row.Width - Scale(16) - Scale(44), row.Height), P.Text,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                };
                _list.Controls.Add(row);
                y += Scale(34);
                idx = j;
            }
            if (_items.Count == 0)
            {
                Label empty = new Label();
                empty.Text = "暂无自定义配置——选好画笔后在月历上点选即可标记";
                empty.Font = _fSub;
                empty.ForeColor = P.Sub;
                empty.BackColor = _list.BackColor;
                empty.AutoSize = true;
                empty.Location = new Point(Scale(16), Scale(10));
                _list.Controls.Add(empty);
            }
            Label tail = new Label();
            tail.Size = new Size(1, Scale(10));
            tail.Location = new Point(0, y);
            _list.Controls.Add(tail);
        }

        // 写盘（逐日一行，按日期排序）+ 即时重载日历
        private void Persist()
        {
            try
            {
                _items.Sort(delegate(HolidayOverrideEntry a, HolidayOverrideEntry b) { return a.Start.CompareTo(b.Start); });
                Directory.CreateDirectory(Path.GetDirectoryName(CalendarData.OverrideFilePath));
                List<string> lines = new List<string>(Header.Split(new[] { "\r\n" }, StringSplitOptions.None));
                foreach (HolidayOverrideEntry en in _items)
                    lines.Add((en.Work ? "班 " : "休 ") + en.Start.ToString("yyyy-MM-dd"));
                if (_extra.Count > 0) lines.AddRange(_extra); // 解析失败的历史行原样保留
                File.WriteAllLines(CalendarData.OverrideFilePath, lines.ToArray());
            }
            catch (Exception ex)
            {
                MessageBox.Show("保存失败：" + ex.Message, Text);
                return;
            }
            CalendarData.ReloadOverrides();
            RebuildList();
            if (_cal != null) _cal.Invalidate();
        }
    }

    // ============================ 设置窗口 ============================

    // U1 设置窗重构：左侧分类导航 + 右侧行式布局（标题+灰色说明+右控件，参考 Win11 设置/ElevenClock）。
    // 无边框圆角自绘，跟随 PanelPalette 深浅色主题与强调色；改动即时保存（文本框失焦/回车生效）。
    // 坐标按 96dpi 设计、经 Scale() 按 DPI 缩放（AutoScaleMode 关闭，避免双重缩放）。
    internal sealed class SettingsForm : Form
    {
        private readonly ClockForm _clock;
        private PanelPalette P;
        private float _s;
        private int _navW, _headH;

        private Font _fHeader, _fNav, _fPage, _fTitle, _fDesc, _fCtl, _fClose;
        private readonly List<Font> _fonts = new List<Font>(); // 统一在窗体关闭时释放

        private Panel _nav, _content;
        private int _page;                 // 当前导航页：0 外观 1 时钟 2 提醒与交互 3 假日与日程 4 数据与备份
        private int _navHot = -1;
        private bool _closeHot;
        private Rectangle _closeRect;

        private bool _building;            // 构建页面期间抑制即时保存事件
        private bool _textDirty;           // 文本框有未提交编辑（失焦/回车/关窗时兜底提交）
        private int _rowY;                 // 构建当前页时的行游标

        // 当前页控件引用（切页重建；即时保存模式下无跨页脏状态）
        private CheckBox _cbSeconds, _cbWeekday, _cbDateLine, _cbLocal, _cbTz2, _cbWeekNum, _cbAutoFetch, _cbAutoStart, _cbHotkey;
        private TextBox _tbFormat, _tbTzLabel;
        private ComboBox _cboTz, _cboMainTz, _cboClickL, _cboClickM, _cboAdv;
        private RadioButton _rbFollow, _rbLight, _rbDark;
        private Label _lblFetch;
        private string _accent;
        private Button[] _swatchBtns;   // 强调色色板（选中态标 ✓）
        private string[] _swatchHtml;

        private static readonly string[] NavItems = { "外观", "时钟", "提醒与交互", "假日与日程", "数据与备份" };

        // 时钟点击动作文案（下标即动作枚举：0=面板 1=设置 2=新建日程 3=无）
        private static readonly string[] ClickActions = { "打开日历面板", "打开设置", "新建日程", "无操作" };
        private static readonly int[] _advOptions = { 0, 1, 3, 5, 10, 15, 30 };

        // F3：主时区候选（北京默认 + 跟随本机 + 常用城市）；第二时区沿用城市表
        private static readonly SettingsForm.TzItem[] MainTzOptions =
        {
            new SettingsForm.TzItem("北京（默认）", "China Standard Time"),
            new SettingsForm.TzItem("跟随本机", MainClock.LocalMarker),
            new SettingsForm.TzItem("协调世界时", "UTC"),
            new SettingsForm.TzItem("伦敦", "GMT Standard Time"),
            new SettingsForm.TzItem("纽约", "Eastern Standard Time"),
            new SettingsForm.TzItem("洛杉矶", "Pacific Standard Time"),
            new SettingsForm.TzItem("东京", "Tokyo Standard Time"),
            new SettingsForm.TzItem("新加坡", "Singapore Standard Time"),
            new SettingsForm.TzItem("悉尼", "AUS Eastern Standard Time"),
            new SettingsForm.TzItem("曼谷", "SE Asia Standard Time"),
            new SettingsForm.TzItem("迪拜", "Arabian Standard Time"),
            new SettingsForm.TzItem("莫斯科", "Russia Time Zone 3"),
        };

        private static readonly SettingsForm.TzItem[] TzOptions =
        {
            new SettingsForm.TzItem("协调世界时", "UTC"),
            new SettingsForm.TzItem("伦敦", "GMT Standard Time"),
            new SettingsForm.TzItem("纽约", "Eastern Standard Time"),
            new SettingsForm.TzItem("洛杉矶", "Pacific Standard Time"),
            new SettingsForm.TzItem("东京", "Tokyo Standard Time"),
            new SettingsForm.TzItem("新加坡", "Singapore Standard Time"),
            new SettingsForm.TzItem("悉尼", "AUS Eastern Standard Time"),
            new SettingsForm.TzItem("曼谷", "SE Asia Standard Time"),
            new SettingsForm.TzItem("迪拜", "Arabian Standard Time"),
            new SettingsForm.TzItem("莫斯科", "Russia Time Zone 3"),
        };

        private class TzItem
        {
            public string Label, Id;
            public TzItem(string label, string id) { Label = label; Id = id; }
            public override string ToString()
            {
                string off = OffsetText(Id);
                return off.Length > 0 ? Label + "（" + off + "）" : Label;
            }
        }

        // 当前 UTC 偏移（含夏令时）；"Local"=本机时区，查不到的 Id 回退空串（只显示城市名）
        private static string OffsetText(string id)
        {
            try
            {
                TimeZoneInfo z = id == MainClock.LocalMarker ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(id);
                int m = (int)Math.Round(z.GetUtcOffset(DateTime.Now).TotalMinutes);
                string sign = m == 0 ? "±" : (m < 0 ? "-" : "+");
                m = Math.Abs(m);
                return "UTC" + sign + (m % 60 == 0 ? (m / 60).ToString() : (m / 60) + ":" + (m % 60).ToString("00"));
            }
            catch { return ""; }
        }

        private static int IndexOfId(SettingsForm.TzItem[] options, string id)
        {
            for (int i = 0; i < options.Length; i++)
                if (options[i].Id == id) return i;
            return 0; // 未知 Id（手改 ini 出错等）回退第一项
        }

        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private int Scale(int v) { return (int)Math.Round(v * _s); }

        public SettingsForm(ClockForm clock)
        {
            _clock = clock;
            _accent = Settings.Accent;
            Text = Brand.DisplayName + " · 设置";
            Icon = AppIcon.Shared;          // 任务栏/Alt-Tab 处显示品牌图标
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true; // 无任务栏按钮的无边框窗：置顶避免被其他窗口盖住后找不到
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None; // 坐标用 Scale() 手动缩放

            _s = 1f;
            try { using (Graphics g = CreateGraphics()) _s = g.DpiX / 96f; } catch { }
            int w = Scale(720), h = Scale(520);
            _navW = Scale(168); _headH = Scale(48);
            ClientSize = new Size(w, h);
            P = PanelPalette.Load();
            BackColor = P.Back;
            MakeFonts();
            // Region 覆盖整窗（含最后一列像素），避免右/下边缘透出桌面底色
            using (GraphicsPath p = UiDraw.RoundedPath(new Rectangle(0, 0, w, h), Scale(10)))
                Region = new Region(p);

            // 设置窗弹出在时钟所在的屏幕（副屏任务栏 → 副屏设置窗）
            Screen scr = _clock != null && !_clock.IsDisposed && !_clock.Bounds.IsEmpty
                ? Screen.FromRectangle(_clock.Bounds)
                : Screen.PrimaryScreen;
            var wa = scr.WorkingArea;
            Location = new Point(wa.Right - Width - Scale(24), wa.Bottom - Height - Scale(48));

            _closeRect = new Rectangle(w - Scale(16) - Scale(32), Scale(8), Scale(32), Scale(32));

            // 左侧分类导航（自绘：选中 SelBg+强调色，悬停 Hover；双缓冲防悬停闪烁）
            _nav = new DbPanel();
            _nav.Location = new Point(0, _headH);
            _nav.Size = new Size(_navW, h - _headH);
            _nav.BackColor = P.Back;
            _nav.Cursor = Cursors.Hand;
            _nav.Paint += NavPaint;
            _nav.MouseMove += delegate(object s, MouseEventArgs e)
            {
                int i = NavHit(e.Location);
                if (i != _navHot)
                {
                    int old = _navHot;
                    _navHot = i;
                    if (old >= 0) _nav.Invalidate(NavRect(old)); // 只重绘悬停变化的两项，避免整栏闪动
                    if (i >= 0) _nav.Invalidate(NavRect(i));
                }
            };
            _nav.MouseLeave += delegate
            {
                if (_navHot != -1) { _nav.Invalidate(NavRect(_navHot)); _navHot = -1; }
            };
            _nav.MouseClick += delegate(object s, MouseEventArgs e)
            {
                int i = NavHit(e.Location);
                if (i >= 0 && i != _page) { FlushText(); _page = i; BuildPage(); _nav.Invalidate(); }
            };
            Controls.Add(_nav);

            // 右侧内容区由 BuildPage() 按当前页整块创建（每次切页重建，无滚动残留）

            FormClosing += delegate { FlushText(); }; // 文本框未失焦的编辑兜底提交（Esc 直接关窗时）
            FormClosed += delegate
            {
                foreach (Font f in _fonts) f.Dispose();
                _fonts.Clear();
            };

            BuildPage();
        }

        private void MakeFonts()
        {
            _fHeader = AddFont(new Font("Microsoft YaHei UI", 11F, FontStyle.Bold));
            _fNav = AddFont(new Font("Microsoft YaHei UI", 9.5F));
            _fPage = AddFont(new Font("Microsoft YaHei UI", 11.5F, FontStyle.Bold));
            _fTitle = AddFont(new Font("Microsoft YaHei UI", 9.5F));
            _fDesc = AddFont(new Font("Microsoft YaHei UI", 8.25F));
            _fCtl = AddFont(new Font("Microsoft YaHei UI", 9F));
            _fClose = AddFont(new Font("Segoe UI", 12F));
        }

        private Font AddFont(Font f) { _fonts.Add(f); return f; }

        // ---------- 导航 ----------

        private Rectangle NavRect(int i)
        {
            return new Rectangle(Scale(12), Scale(12) + i * Scale(44), _nav.Width - Scale(24), Scale(36));
        }

        private int NavHit(Point p)
        {
            int i = (p.Y - Scale(12)) / Scale(44);
            if (i < 0 || i >= NavItems.Length) return -1;
            return NavRect(i).Contains(p) ? i : -1;
        }

        private void NavPaint(object s, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = 0; i < NavItems.Length; i++)
            {
                Rectangle r = NavRect(i);
                if (i == _page)
                {
                    using (SolidBrush b = new SolidBrush(P.SelBg)) g.FillPath(b, UiDraw.RoundedPath(r, Scale(6)));
                }
                else if (i == _navHot)
                {
                    using (SolidBrush b = new SolidBrush(P.Hover)) g.FillPath(b, UiDraw.RoundedPath(r, Scale(6)));
                }
                TextRenderer.DrawText(g, NavItems[i], _fNav, r, i == _page ? P.Accent : P.Text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
            using (Pen pen = new Pen(P.Border))
                g.DrawLine(pen, _nav.Width - 1, 0, _nav.Width - 1, _nav.Height);
        }

        // ---------- 页面构建 ----------

        private void BuildPage()
        {
            _building = true;
            // 内容面板整块重建：靠 AutoScroll 开关重置滚动会残留上一页的滚动量
            // （SuspendLayout 期间被恢复），把新页整体顶下去形成顶部大片留白；
            // 新面板从零开始，双缓冲同时消除滚动重绘闪烁
            if (_content != null)
            {
                Controls.Remove(_content);
                _content.Dispose();
            }
            _content = new DbPanel();
            _content.Location = new Point(_navW + 1, _headH);
            _content.Size = new Size(ClientSize.Width - _navW - 1, ClientSize.Height - _headH);
            _content.AutoScroll = true;
            _content.BackColor = P.Back;
            _content.Paint += delegate(object s, PaintEventArgs e2)
            {
                using (Pen pen = new Pen(P.Border)) e2.Graphics.DrawLine(pen, 0, 0, _content.Width, 0);
            };
            Controls.Add(_content);
            _content.BringToFront();
            _rowY = 0;
            switch (_page)
            {
                case 0: BuildAppearance(); break;
                case 1: BuildClock(); break;
                case 2: BuildInteract(); break;
                case 3: BuildHoliday(); break;
                case 4: BuildData(); break;
            }
            // 尾部留白（撑出滚动余量）
            Label tail = new Label();
            tail.Size = new Size(1, Scale(18));
            tail.Location = new Point(0, _rowY);
            tail.BackColor = P.Back;
            _content.Controls.Add(tail);
            _content.Select(); // 滚轮消息发给焦点控件：把焦点交给内容面板，切页后滚轮即可直接滚动
            _textDirty = false;
            _building = false;
        }

        private void AddPageTitle(string text)
        {
            Label l = new Label();
            l.Text = text;
            l.Font = _fPage;
            l.ForeColor = P.Text;
            l.BackColor = P.Back;
            l.AutoSize = true;
            l.Location = new Point(Scale(28), Scale(16));
            _content.Controls.Add(l);
            _rowY = Scale(16) + Scale(36);
        }

        // 一行：左侧标题(+灰色说明)，右侧控件，底部 1px 分隔线。
        // 返回说明 Label（无说明时返回 null）——「立即更新」行的动态状态文本用。
        private Label AddRow(string title, string desc, Control right, bool danger)
        {
            int padL = Scale(28), padR = Scale(24);
            int rowH = desc != null ? Scale(58) : Scale(44);

            Label t = new Label();
            t.Text = title;
            t.Font = _fTitle;
            t.ForeColor = danger ? P.Red : P.Text;
            t.BackColor = P.Back;
            t.AutoSize = true;
            t.Location = new Point(padL, _rowY + (desc != null ? Scale(9) : Scale(13)));
            _content.Controls.Add(t);

            Label descLabel = null;
            if (desc != null)
            {
                descLabel = new Label();
                descLabel.Text = desc;
                descLabel.Font = _fDesc;
                descLabel.ForeColor = P.Sub;
                descLabel.BackColor = P.Back;
                descLabel.AutoSize = true;
                descLabel.Location = new Point(padL, _rowY + Scale(31));
                _content.Controls.Add(descLabel);
            }

            if (right != null)
            {
                right.Font = _fCtl;
                right.BackColor = P.Back;
                right.ForeColor = P.Text;
                int cw = right is CheckBox ? right.GetPreferredSize(Size.Empty).Width : right.Width;
                right.Location = new Point(_content.Width - padR - cw, _rowY + (rowH - right.Height) / 2);
                _content.Controls.Add(right);
                right.BringToFront(); // WinForms 后加的 z 序在底：说明 Label 若过长延伸到按钮 x 区会盖住按钮（MCP 行实测），右侧控件一律提到最上层
            }

            Label sep = new Label();
            sep.BackColor = P.Border;
            sep.Location = new Point(padL, _rowY + rowH);
            sep.Size = new Size(_content.Width - padL - padR, 1);
            _content.Controls.Add(sep);
            _rowY += rowH;
            return descLabel;
        }

        // 全宽输入行：标题+说明在上，控件整行铺在下（Win11 文本输入行式样，避免长说明与右对齐控件相撞）
        private void AddRowFull(string title, string desc, Control right)
        {
            int padL = Scale(28), padR = Scale(24);
            int rowH = Scale(88);

            Label t = new Label();
            t.Text = title;
            t.Font = _fTitle;
            t.ForeColor = P.Text;
            t.BackColor = P.Back;
            t.AutoSize = true;
            t.Location = new Point(padL, _rowY + Scale(9));
            _content.Controls.Add(t);

            if (desc != null)
            {
                Label d = new Label();
                d.Text = desc;
                d.Font = _fDesc;
                d.ForeColor = P.Sub;
                d.BackColor = P.Back;
                d.AutoSize = true;
                d.Location = new Point(padL, _rowY + Scale(31));
                _content.Controls.Add(d);
            }

            right.Location = new Point(padL, _rowY + Scale(50));
            right.Width = _content.Width - padL - padR;
            _content.Controls.Add(right);

            Label sep = new Label();
            sep.BackColor = P.Border;
            sep.Location = new Point(padL, _rowY + rowH);
            sep.Size = new Size(_content.Width - padL - padR, 1);
            _content.Controls.Add(sep);
            _rowY += rowH;
        }

        // ---------- 通用控件工厂（统一接入主题色 + 即时保存事件） ----------

        private CheckBox NewCheck(bool val)
        {
            CheckBox cb = new CheckBox();
            cb.AutoSize = true;
            cb.Checked = val;
            cb.ForeColor = P.Text;
            cb.BackColor = P.Back;
            cb.Font = _fCtl;
            cb.CheckedChanged += delegate { Apply(); };
            return cb;
        }

        private ComboBox NewCombo(int w, int selIdx, object[] items)
        {
            ComboBox c = new ComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.Size = new Size(w, Scale(24));
            foreach (object o in items) c.Items.Add(o);
            c.SelectedIndex = selIdx;
            c.SelectedIndexChanged += delegate { Apply(); };
            return c;
        }

        private RadioButton NewRadio(string text, bool val)
        {
            RadioButton rb = new RadioButton();
            rb.Text = text;
            rb.AutoSize = true;
            rb.Checked = val;
            rb.ForeColor = P.Text;
            rb.BackColor = P.Back;
            rb.Font = _fCtl;
            rb.CheckedChanged += delegate { Apply(); };
            return rb;
        }

        private RoundButton NewButton(string text, int w, bool primary)
        {
            RoundButton b = new RoundButton();
            b.Text = text;
            b.Size = new Size(w, Scale(30));
            b.Font = _fCtl;
            b.Primary = primary;
            b.Accent = P.Accent;
            if (primary) b.TextC = Color.White;
            else { b.TextC = P.Text; b.NeutralBg = P.BtnBg; b.NeutralBorder = P.Border; }
            return b;
        }

        // 文本框外包圆角描边容器（AgendaEditor 同款视觉）；失焦/回车提交，输入仅标脏
        private Panel NewTextWrap(TextBox tb, int w, int h)
        {
            Panel box = new Panel();
            box.Size = new Size(w, h);
            Color bg = P.Dark ? Color.FromArgb(40, 40, 40) : Color.FromArgb(250, 250, 250);
            Color bd = P.Dark ? Color.FromArgb(72, 72, 72) : Color.FromArgb(216, 216, 216);
            box.Paint += delegate(object s, PaintEventArgs e2)
            {
                Graphics g = e2.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Rectangle rb = new Rectangle(0, 0, box.Width - 1, box.Height - 1);
                using (GraphicsPath p = UiDraw.RoundedPath(rb, 6))
                {
                    using (SolidBrush b = new SolidBrush(bg)) g.FillPath(b, p);
                    using (Pen pen = new Pen(bd)) g.DrawPath(pen, p);
                }
            };
            tb.BorderStyle = BorderStyle.None;
            tb.Font = _fCtl;
            tb.BackColor = bg;
            tb.ForeColor = P.Text;
            tb.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right; // AddRowFull 拉宽容器时跟随
            tb.Width = w - Scale(20);
            tb.Location = new Point(Scale(10), (h - tb.Height) / 2);
            tb.TextChanged += delegate { _textDirty = true; };
            tb.LostFocus += delegate { FlushText(); };
            tb.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; FlushText(); }
            };
            box.Controls.Add(tb);
            return box;
        }

        private Panel NewThemeRadios()
        {
            Panel pn = new Panel();
            pn.BackColor = P.Back;
            pn.Size = new Size(Scale(340), Scale(28));
            _rbFollow = NewRadio("跟随系统", Settings.ThemeMode == 0);
            _rbLight = NewRadio("浅色", Settings.ThemeMode == 1);
            _rbDark = NewRadio("深色", Settings.ThemeMode == 2);
            _rbFollow.Location = new Point(0, Scale(3));
            _rbLight.Location = new Point(Scale(112), Scale(3));
            _rbDark.Location = new Point(Scale(186), Scale(3));
            pn.Controls.AddRange(new Control[] { _rbFollow, _rbLight, _rbDark });
            return pn;
        }

        private Panel NewSwatches()
        {
            Panel pn = new Panel();
            pn.BackColor = P.Back;
            pn.Size = new Size(Scale(318), Scale(30));
            string[] swatches = { "#4472C4", "#C94F4F", "#2E8B57", "#D97941", "#7A5FB5", "#0F8A8A" };
            _swatchHtml = swatches;
            _swatchBtns = new Button[swatches.Length];
            for (int i = 0; i < swatches.Length; i++)
            {
                string c = swatches[i];
                Button b = new Button();
                b.Size = new Size(Scale(26), Scale(26));
                b.Location = new Point(i * Scale(34), Scale(2));
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderSize = 0;
                b.BackColor = ColorTranslator.FromHtml(c);
                b.ForeColor = Color.White;
                b.Font = _fCtl;
                b.Click += delegate { _accent = c; MarkSwatch(); Apply(); };
                _swatchBtns[i] = b;
                pn.Controls.Add(b);
            }
            MarkSwatch(); // 当前强调色标"✓"
            RoundButton custom = new RoundButton();
            custom.Text = "自定义…";
            custom.Size = new Size(Scale(76), Scale(28));
            custom.Location = new Point(6 * Scale(34) + Scale(2), Scale(1));
            custom.Primary = false;
            custom.Accent = P.Accent;
            custom.TextC = P.Sub;
            custom.NeutralBg = P.BtnBg;
            custom.NeutralBorder = P.Border;
            custom.Font = _fCtl;
            custom.Click += delegate
            {
                ColorDialog cd = new ColorDialog();
                cd.FullOpen = true;
                try { cd.Color = ColorTranslator.FromHtml(_accent); } catch { }
                if (cd.ShowDialog(this) == DialogResult.OK)
                {
                    _accent = "#" + cd.Color.R.ToString("X2") + cd.Color.G.ToString("X2") + cd.Color.B.ToString("X2");
                    MarkSwatch();
                    Apply();
                }
            };
            pn.Controls.Add(custom);
            return pn;
        }

        // ---------- 页 0 外观 ----------

        private void BuildAppearance()
        {
            AddPageTitle("外观");
            AddRow("主题模式", "日历面板与设置窗的深浅配色", NewThemeRadios(), false);
            AddRow("强调色", "选中态、按钮与强调元素的颜色", NewSwatches(), false);
            _cbWeekNum = NewCheck(Settings.ShowWeekNumbers);
            AddRow("显示周数列", "月历左侧显示 ISO 周数", _cbWeekNum, false);
        }

        // ---------- 页 1 时钟 ----------

        private void BuildClock()
        {
            AddPageTitle("时钟");
            _cbSeconds = NewCheck(Settings.ShowSeconds);
            AddRow("显示秒", "时间末尾追加秒数", _cbSeconds, false);
            _cbWeekday = NewCheck(Settings.ShowWeekday);
            AddRow("显示星期", "时间旁显示星期几", _cbWeekday, false);
            _cbDateLine = NewCheck(Settings.ShowDateLine);
            AddRow("显示日期行", "时钟第二行显示日期", _cbDateLine, false);

            _tbFormat = new TextBox();
            _tbFormat.Text = Settings.CustomTimeFormat;
            Panel fmtBox = NewTextWrap(_tbFormat, Scale(220), Scale(30));
            AddRowFull("自定义时间格式", "留空用预设；示例 HH:mm、HH:mm:ss、yyyy-MM-dd", fmtBox);

            _cboMainTz = NewCombo(Scale(240), IndexOfId(MainTzOptions, Settings.MainTzId), MainTzOptions);
            AddRow("主时区", "时钟显示的时区（跟随本机 = 与电脑设置一致）", _cboMainTz, false);

            _cbTz2 = NewCheck(Settings.ShowSecondClock);
            AddRow("第二时区", "在时钟下方追加另一时区", _cbTz2, false);
            _cboTz = NewCombo(Scale(200), IndexOfId(TzOptions, Settings.SecondTzId), TzOptions);
            AddRow("第二时区城市", "第二时区显示的城市", _cboTz, false);
            _tbTzLabel = new TextBox();
            _tbTzLabel.Text = Settings.SecondTzLabel;
            Panel lblBox = NewTextWrap(_tbTzLabel, Scale(160), Scale(30));
            AddRow("第二时区标签", "留空用城市名", lblBox, false);

            _cbLocal = NewCheck(Settings.ShowLocalClock);
            AddRow("显示本地时间", "本机时区≠主时区时显示；一致时自动隐藏", _cbLocal, false);

            // 原右键菜单的低频入口收编到设置窗（菜单只留高频项）
            RoundButton ts = NewButton("打开…", Scale(96), false);
            AddRow("系统时间设置", "打开 Windows 的日期与时间设置", ts, false);
            ts.Click += delegate
            {
                try { Process.Start("ms-settings:dateandtime"); }
                catch { try { Process.Start("control", "timedate.cpl"); } catch { } }
            };

            RoundButton fit = NewButton("重新校准", Scale(96), false);
            AddRow("重新校准位置", "时钟与任务栏系统时钟错位后重新对位", fit, false);
            fit.Click += delegate
            {
                if (_clock != null && !_clock.IsDisposed) _clock.Recalibrate();
            };

            UpdateTz2State();
            _cbTz2.CheckedChanged += delegate { UpdateTz2State(); };
        }

        // 第二时区关闭时置灰城市/标签
        private void UpdateTz2State()
        {
            bool on = _cbTz2 != null && _cbTz2.Checked;
            if (_cboTz != null) _cboTz.Enabled = on;
            if (_tbTzLabel != null && _tbTzLabel.Parent != null) _tbTzLabel.Parent.Enabled = on;
        }

        // ---------- 页 2 提醒与交互 ----------

        private void BuildInteract()
        {
            AddPageTitle("提醒与交互");
            _cboClickL = NewCombo(Scale(150), ClampAction(Settings.ClickActionLeft, 0), ClickActions);
            AddRow("左键单击时钟", "点击任务栏时钟执行的动作", _cboClickL, false);
            _cboClickM = NewCombo(Scale(150), ClampAction(Settings.ClickActionMiddle, 1), ClickActions);
            AddRow("中键单击时钟", "中键点击任务栏时钟执行的动作", _cboClickM, false);
            _cboAdv = NewCombo(Scale(130), AdvIndex(), AdvLabels());
            AddRow("日程提醒提前", "日程开始前弹出气泡提醒的提前量", _cboAdv, false);
            _cbHotkey = NewCheck(Settings.HotkeyEnabled);
            AddRow("全局热键 Ctrl+Alt+C", "打开/关闭日历面板（与其他程序热键冲突时静默放弃）", _cbHotkey, false);
        }

        private static int ClampAction(int v, int defIdx)
        {
            return v >= 0 && v < ClickActions.Length ? v : defIdx;
        }

        private static string[] AdvLabels()
        {
            string[] a = new string[_advOptions.Length];
            for (int i = 0; i < _advOptions.Length; i++) a[i] = _advOptions[i] == 0 ? "不提前" : _advOptions[i] + " 分钟";
            return a;
        }

        private int AdvIndex()
        {
            int i = Array.IndexOf(_advOptions, Settings.RemindAdvanceMinutes);
            return i >= 0 ? i : 0;
        }

        // ---------- 页 3 假日与日程 ----------

        private void BuildHoliday()
        {
            AddPageTitle("假日与日程");
            _cbAutoFetch = NewCheck(Settings.AutoFetchHolidays);
            AddRow("自动更新假日数据", "holiday-cn 数据源，每日一次", _cbAutoFetch, false);

            RoundButton fetch = NewButton("立即更新", Scale(96), false);
            _lblFetch = AddRow("假日数据", FetchStateText(), fetch, false);
            fetch.Click += delegate
            {
                fetch.Enabled = false;
                if (_lblFetch != null) _lblFetch.Text = "正在更新…";
                HolidayFeed.FetchAsync(delegate(bool fetchOk)
                {
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            fetch.Enabled = true;
                            if (_lblFetch != null && !_lblFetch.IsDisposed)
                                _lblFetch.Text = fetchOk ? "更新完成：" + Settings.HolidaysFetchedAt : "更新失败（离线时使用缓存/内置规则）";
                        });
                    }
                    catch { }
                });
            };

            RoundButton hol = NewButton("配置…", Scale(96), false);
            AddRow("节假日配置", "月历上点选标 休/班，再点一次取消；无需记格式", hol, false);
            hol.Click += delegate
            {
                try { new HolidayOverrideForm().ShowDialog(this); }
                catch (Exception ex) { MessageBox.Show("打开节假日配置失败：" + ex.Message, Brand.DisplayName); }
            };

            RoundButton ag = NewButton("管理…", Scale(96), false);
            AddRow("日程管理", "结构化管理日程与倒数日；纯文本编辑为弹窗内可选入口", ag, false);
            ag.Click += delegate
            {
                try { new AgendaManagerForm().ShowDialog(this); }
                catch (Exception ex) { MessageBox.Show("打开日程管理失败：" + ex.Message, Brand.DisplayName); }
            };

            RoundButton fs = NewButton("飞书同步…", Scale(116), false);
            AddRow("飞书同步", "与飞书多维表格双向同步（手机/其他电脑互通）", fs, false);
            fs.Click += delegate
            {
                try { new FeishuSyncForm().ShowDialog(this); }
                catch (Exception ex) { MessageBox.Show("打开飞书同步失败：" + ex.Message, Brand.DisplayName); }
            };
        }

        // ---------- 页 4 数据与备份 ----------

        private void BuildData()
        {
            AddPageTitle("数据与备份");
            _cbAutoStart = NewCheck(ClockForm.IsAutoStart());
            AddRow("开机自启", "登录 Windows 时自动启动", _cbAutoStart, false);

            RoundButton exp = NewButton("导出配置…", Scale(116), false);
            AddRow("导出配置", "设置+节假日+日程打包为单文件备份", exp, false);
            exp.Click += delegate
            {
                try
                {
                    SaveFileDialog dlg = new SaveFileDialog();
                    dlg.Filter = "配置备份 (*.txt)|*.txt";
                    dlg.FileName = Brand.DisplayName + "-备份-" + DateTime.Now.ToString("yyyyMMdd") + ".txt";
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        ConfigBundle.Export(dlg.FileName);
                        MessageBox.Show("已导出到：\n" + dlg.FileName, Brand.DisplayName);
                    }
                }
                catch (Exception ex) { MessageBox.Show("导出失败：" + ex.Message, Brand.DisplayName); }
            };

            RoundButton imp = NewButton("导入配置…", Scale(116), false);
            AddRow("导入配置", "从备份文件还原，导入后立即生效", imp, false);
            imp.Click += delegate
            {
                try
                {
                    OpenFileDialog dlg = new OpenFileDialog();
                    dlg.Filter = "配置备份 (*.txt)|*.txt";
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        if (ConfigBundle.Import(dlg.FileName))
                        {
                            if (_clock != null && !_clock.IsDisposed) _clock.RefreshSettings();
                            MessageBox.Show("导入成功，设置已应用。", Brand.DisplayName);
                            Retheme(); // 重建当前页 + 重载主题（导入可能改了主题/强调色）
                        }
                        else MessageBox.Show("文件格式不符（缺少配置备份文件头或 settings 段）。", Brand.DisplayName);
                    }
                }
                catch (Exception ex) { MessageBox.Show("导入失败：" + ex.Message, Brand.DisplayName); }
            };

            RoundButton reset = NewButton("恢复默认设置", Scale(120), false);
            AddRow("恢复默认设置", "仅重置设置项；日程、节假日与飞书同步配置不受影响", reset, true);
            reset.Click += delegate
            {
                if (MessageBox.Show("恢复默认设置？\n日程、节假日与飞书同步配置不受影响。", Brand.DisplayName,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                Settings.ResetToDefaults();
                if (_clock != null && !_clock.IsDisposed) _clock.RefreshSettings();
                Retheme();
            };

            // MCP 接入（本地 AI 读/写日程，面向开发者）：bridge 是独立 stdio 小程序，由 AI 宿主
            // 拉起，直读/原子写 agenda.txt；本程序 15 秒内自动感知外部改动（见 README「MCP 接入」）。
            // 此处只提供一键复制接入配置——无需本程序放行任何权限
            RoundButton mcp = NewButton("复制接入配置", Scale(116), false);
            AddRow("MCP 接入（本地 AI）", "复制 mcpServers 配置 JSON，粘贴到 AI 宿主即可读写日程", mcp, false);
            mcp.Click += delegate
            {
                try
                {
                    string bridge = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ChinaClockMcpBridge.exe");
                    bool has = File.Exists(bridge);
                    string cmd = (has ? bridge : "D:/path/to/ChinaClockMcpBridge.exe").Replace("\\", "/");
                    // 便携数据目录（审查 R08）：GUI 经 CHINA_CLOCK_DATA_DIR 运行时，接入配置
                    // 必须把同一目录传给 bridge——宿主不继承 GUI 的环境变量，缺了会各自
                    // 回落 %APPDATA% 各读一套日程
                    string defaultDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ChinaClock");
                    bool portable = !string.Equals(AgendaStore.DataDir, defaultDir, StringComparison.OrdinalIgnoreCase);
                    string envJson = portable
                        ? ",\"env\":{\"CHINA_CLOCK_DATA_DIR\":\"" + AgendaStore.DataDir.Replace("\\", "\\\\") + "\"}"
                        : "";
                    Clipboard.SetText("{\"mcpServers\":{\"china-clock\":{\"command\":\"" + cmd + "\",\"args\":[]" + envJson + "}}}");
                    MessageBox.Show(has
                        ? "已复制接入配置 JSON。\n\n粘贴到 AI 宿主的 MCP 配置（mcpServers）并重启宿主，\n即可对 AI 说「看看我这周有什么日程」。\n\nbridge 路径：" + bridge
                        + (portable ? "\n已包含便携数据目录（与界面共用同一份日程）：" + AgendaStore.DataDir : "")
                        : "已复制接入配置 JSON（其中 bridge 路径是占位符）。\n\n未在本程序目录找到 ChinaClockMcpBridge.exe——\n请按 README 编译后与本程序放同一目录，再重新复制。",
                        Brand.DisplayName);
                }
                catch (Exception ex) { MessageBox.Show("复制失败：" + ex.Message, Brand.DisplayName); }
            };
        }

        // ---------- 即时保存 ----------

        // 当前页控件值 → Settings → 写盘 → 刷新时钟；页 0 主题/强调色变更时自身即时换肤
        private void Apply()
        {
            if (_building) return;
            int oldTheme = Settings.ThemeMode;
            string oldAccent = Settings.Accent;
            switch (_page)
            {
                case 0:
                    Settings.ShowWeekNumbers = _cbWeekNum.Checked;
                    Settings.ThemeMode = _rbDark.Checked ? 2 : (_rbLight.Checked ? 1 : 0);
                    Settings.Accent = _accent;
                    break;
                case 1:
                    Settings.ShowSeconds = _cbSeconds.Checked;
                    Settings.ShowWeekday = _cbWeekday.Checked;
                    Settings.ShowDateLine = _cbDateLine.Checked;
                    Settings.ShowLocalClock = _cbLocal.Checked;
                    Settings.CustomTimeFormat = _tbFormat.Text.Trim();
                    SettingsForm.TzItem mainTz = _cboMainTz.SelectedItem as SettingsForm.TzItem;
                    if (mainTz != null) Settings.MainTzId = mainTz.Id;
                    Settings.ShowSecondClock = _cbTz2.Checked;
                    SettingsForm.TzItem tz = _cboTz.SelectedItem as SettingsForm.TzItem;
                    if (tz != null)
                    {
                        Settings.SecondTzId = tz.Id;
                        if (_tbTzLabel.Text.Trim().Length > 0) Settings.SecondTzLabel = _tbTzLabel.Text.Trim();
                        else Settings.SecondTzLabel = tz.Label;
                    }
                    break;
                case 2:
                    if (_cboClickL.SelectedIndex >= 0) Settings.ClickActionLeft = _cboClickL.SelectedIndex;
                    if (_cboClickM.SelectedIndex >= 0) Settings.ClickActionMiddle = _cboClickM.SelectedIndex;
                    if (_cboAdv.SelectedIndex >= 0) Settings.RemindAdvanceMinutes = _advOptions[_cboAdv.SelectedIndex];
                    Settings.HotkeyEnabled = _cbHotkey.Checked;
                    break;
                case 3:
                    Settings.AutoFetchHolidays = _cbAutoFetch.Checked;
                    break;
                case 4:
                    ClockForm.SetAutoStart(_cbAutoStart.Checked);
                    break;
            }
            Settings.Save();
            if (_clock != null && !_clock.IsDisposed) _clock.RefreshSettings();
            if (_page == 0 && (Settings.ThemeMode != oldTheme ||
                !string.Equals(Settings.Accent, oldAccent, StringComparison.OrdinalIgnoreCase)))
                Retheme();
        }

        // 文本框编辑提交（失焦/回车/关窗兜底）；无未提交编辑时为空操作
        private void FlushText()
        {
            if (_building || !_textDirty) return;
            _textDirty = false;
            Apply();
        }

        // 主题/强调色变更（或导入/恢复默认）后：重载配色并重建当前页
        private void Retheme()
        {
            P = PanelPalette.Load();
            BackColor = P.Back;
            _nav.BackColor = P.Back;
            _content.BackColor = P.Back;
            MakeFonts(); // 旧字体在窗体关闭时统一释放
            Invalidate();
            _nav.Invalidate();
            BuildPage();
        }

        // 色板选中态：与当前 _accent 一致的色块标 ✓
        private void MarkSwatch()
        {
            if (_swatchBtns == null || _swatchHtml == null) return;
            for (int i = 0; i < _swatchBtns.Length; i++)
                _swatchBtns[i].Text = string.Equals(_swatchHtml[i], _accent, StringComparison.OrdinalIgnoreCase) ? "✓" : "";
        }

        private static string FetchStateText()
        {
            return Settings.HolidaysFetchedAt.Length > 0 ? "上次更新：" + Settings.HolidaysFetchedAt : "尚未更新（离线时使用缓存/内置规则）";
        }

        // ---------- 无边框窗：头部绘制 / 拖动 / 关闭 ----------

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = UiDraw.RoundedPath(new Rectangle(0, 0, ClientSize.Width - 1, ClientSize.Height - 1), Scale(10)))
            using (Pen pen = new Pen(P.Border))
                g.DrawPath(pen, p);
            TextRenderer.DrawText(g, Brand.DisplayName + " · 设置", _fHeader,
                new Rectangle(Scale(20), 0, _navW - Scale(40), _headH), P.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (_closeHot)
                using (SolidBrush b = new SolidBrush(P.Hover))
                    g.FillPath(b, UiDraw.RoundedPath(_closeRect, Scale(6)));
            TextRenderer.DrawText(g, "×", _fClose, _closeRect, _closeHot ? P.Text : P.Sub,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool hot = _closeRect.Contains(e.Location);
            if (hot != _closeHot) { _closeHot = hot; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_closeHot) { _closeHot = false; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (_closeRect.Contains(e.Location)) { Close(); return; }
            if (e.Y < _headH)
            {
                // 标题栏拖动（无边框窗）
                ReleaseCapture();
                SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Close(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }

    // ============================ 应用图标 ============================
    // 刻豆 / Tickumo 品牌图标：橙色折角豆子，固定品牌色，与可调界面强调色独立。
    // make-ico.ps1 直接复用本类生成 EXE 图标，避免托盘与 EXE 的绘制实现分叉。
    internal static class AppIcon
    {
        // 托盘 100%~200% DPI 常用档（16/20/24/32）+ 窗体/Alt-Tab 大档（48/64）。
        // 每档按目标尺寸独立绘制而非大图缩放，小尺寸下笔画粗细单独适配（不糊不粘）。
        private static readonly int[] FrameSizes = { 16, 20, 24, 32, 48, 64 };

        // 共享单例：托盘 NotifyIcon 与各窗体 Form.Icon 复用。Form/NotifyIcon 均不
        // 拥有 Icon 的所有权（不会重复释放），常驻进程随进程回收，无需显式 Dispose
        public static readonly Icon Shared = Build();

        // 组装多尺寸 ICO 字节流（PNG 帧格式，Vista+ 全支持；内联供自测校验帧结构）
        public static byte[] BuildIcoBytes()
        {
            return BuildIcoBytes(FrameSizes);
        }

        // The export script supplies 128/256px frames as well; runtime uses six
        // small frames to keep the tray/window icon lightweight.
        public static byte[] BuildIcoBytes(int[] sizes)
        {
            List<byte[]> frames = new List<byte[]>();
            foreach (int s in sizes)
            {
                using (Bitmap b = new Bitmap(s, s))
                {
                    using (Graphics g = Graphics.FromImage(b)) DrawMark(g, s);
                    using (MemoryStream ps = new MemoryStream())
                    {
                        b.Save(ps, System.Drawing.Imaging.ImageFormat.Png);
                        frames.Add(ps.ToArray());
                    }
                }
            }
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                w.Write((ushort)0);                          // 保留位
                w.Write((ushort)1);                          // 类型：1=图标
                w.Write((ushort)frames.Count);               // 帧数
                int offset = 6 + 16 * frames.Count;          // 目录 + 各帧数据
                for (int i = 0; i < frames.Count; i++)
                {
                    int s = sizes[i];
                    w.Write((byte)(s >= 256 ? 0 : s));       // 宽（0=256）
                    w.Write((byte)(s >= 256 ? 0 : s));       // 高
                    w.Write((byte)0);                        // 调色板色数（PNG 帧填 0）
                    w.Write((byte)0);                        // 保留
                    w.Write((ushort)1);                      // 色平面数
                    w.Write((ushort)32);                     // 位深
                    w.Write((uint)frames[i].Length);         // 帧数据长度
                    w.Write((uint)offset);                   // 帧数据偏移
                    offset += frames[i].Length;
                }
                foreach (byte[] f in frames) w.Write(f);
                w.Flush();
                return ms.ToArray();
            }
        }

        private static Icon Build()
        {
            using (MemoryStream ms = new MemoryStream(BuildIcoBytes()))
                return new Icon(ms);
        }

        // Tickumo: orange folded-page bean on lavender. The 16/20px version
        // removes the arm/feet and enlarges the face so the tray stays legible.
        // Coordinates use a 128-unit canvas; docs/brand/*.svg share this geometry.
        public static void DrawMark(Graphics g, int size)
        {
            GraphicsState state = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.ScaleTransform(size / 128f, size / 128f);
                bool small = size <= 20;
                Color ink = Color.FromArgb(41, 29, 54);
                using (SolidBrush dark = new SolidBrush(ink))
                using (SolidBrush orange = new SolidBrush(Color.FromArgb(255, 107, 40)))
                using (SolidBrush lavender = new SolidBrush(Color.FromArgb(225, 214, 255)))
                using (SolidBrush yellow = new SolidBrush(Color.FromArgb(255, 233, 137)))
                using (Pen edge = new Pen(ink, small ? 5f : 3.6f))
                {
                    edge.LineJoin = LineJoin.Round;
                    edge.StartCap = LineCap.Round;
                    edge.EndCap = LineCap.Round;
                    using (GraphicsPath tile = RoundedPath(7f, 7f, 114f, 25f))
                        g.FillPath(lavender, tile);
                    if (!small)
                        using (GraphicsPath feet = FeetPath()) g.FillPath(dark, feet);
                    using (GraphicsPath body = small ? SmallBodyPath() : BodyPath())
                    {
                        g.FillPath(orange, body);
                        g.DrawPath(edge, body);
                    }
                    using (GraphicsPath fold = small ? SmallFoldPath() : FoldPath())
                    {
                        g.FillPath(yellow, fold);
                        g.DrawPath(edge, fold);
                    }
                    if (small) g.FillEllipse(dark, 43f, 58f, 10f, 15f);
                    else g.FillEllipse(dark, 46.5f, 57f, 9f, 14f);
                    using (GraphicsPath wink = small ? SmallWinkPath() : WinkPath())
                        g.FillPath(dark, wink);
                }
            }
            finally { g.Restore(state); }
        }

        private static GraphicsPath FeetPath()
        {
            GraphicsPath p = new GraphicsPath();
            p.StartFigure();
            p.AddBezier(33f, 97f, 32f, 102f, 27f, 107f, 30f, 110f);
            p.AddBezier(30f, 110f, 33f, 114f, 42f, 113f, 45f, 109f);
            p.AddLine(45f, 109f, 49f, 99f);
            p.CloseFigure();
            p.StartFigure();
            p.AddLine(66f, 97f, 67f, 105f);
            p.AddBezier(67f, 105f, 63f, 110f, 66f, 113f, 74f, 112f);
            p.AddBezier(74f, 112f, 83f, 112f, 85f, 108f, 79f, 105f);
            p.AddLine(79f, 105f, 77f, 94f);
            p.CloseFigure();
            return p;
        }

        private static GraphicsPath BodyPath()
        {
            GraphicsPath p = new GraphicsPath();
            p.StartFigure();
            p.AddBezier(72f, 20f, 58f, 16f, 42f, 31f, 31f, 48f);
            p.AddBezier(31f, 48f, 21f, 62f, 15f, 78f, 20f, 91f);
            p.AddBezier(20f, 91f, 25f, 104f, 48f, 106f, 65f, 101f);
            p.AddBezier(65f, 101f, 80f, 97f, 91f, 88f, 96f, 77f);
            p.AddBezier(96f, 77f, 104f, 76f, 112f, 66f, 108f, 60f);
            p.AddBezier(108f, 60f, 104f, 53f, 99f, 57f, 96f, 64f);
            p.AddBezier(96f, 64f, 99f, 49f, 85f, 29f, 72f, 20f);
            p.CloseFigure();
            return p;
        }

        private static GraphicsPath FoldPath()
        {
            GraphicsPath p = new GraphicsPath();
            p.StartFigure();
            p.AddBezier(72f, 20f, 72f, 30f, 69f, 38f, 75f, 42f);
            p.AddBezier(75f, 42f, 79f, 46f, 90f, 45f, 96f, 52f);
            p.AddBezier(96f, 52f, 92f, 39f, 82f, 26f, 72f, 20f);
            p.CloseFigure();
            return p;
        }

        private static GraphicsPath WinkPath()
        {
            GraphicsPath p = new GraphicsPath();
            p.StartFigure();
            p.AddLine(66f, 61f, 79f, 57f);
            p.AddBezier(79f, 57f, 80f, 57f, 80f, 59f, 79f, 62f);
            p.AddBezier(79f, 62f, 78f, 68f, 69f, 69f, 69f, 63f);
            p.AddLine(69f, 63f, 66f, 64f);
            p.AddBezier(66f, 64f, 63f, 65f, 63f, 62f, 66f, 61f);
            p.CloseFigure();
            return p;
        }

        private static GraphicsPath SmallBodyPath()
        {
            GraphicsPath p = new GraphicsPath();
            p.StartFigure();
            p.AddBezier(75f, 18f, 61f, 12f, 41f, 29f, 29f, 47f);
            p.AddBezier(29f, 47f, 18f, 63f, 14f, 82f, 23f, 97f);
            p.AddBezier(23f, 97f, 32f, 111f, 57f, 110f, 77f, 98f);
            p.AddBezier(77f, 98f, 98f, 85f, 107f, 62f, 98f, 47f);
            p.AddBezier(98f, 47f, 92f, 35f, 82f, 23f, 75f, 18f);
            p.CloseFigure();
            return p;
        }

        private static GraphicsPath SmallFoldPath()
        {
            GraphicsPath p = new GraphicsPath();
            p.StartFigure();
            p.AddBezier(75f, 18f, 75f, 30f, 72f, 40f, 80f, 44f);
            p.AddBezier(80f, 44f, 86f, 48f, 95f, 47f, 101f, 57f);
            p.AddBezier(101f, 57f, 99f, 41f, 85f, 23f, 75f, 18f);
            p.CloseFigure();
            return p;
        }

        private static GraphicsPath SmallWinkPath()
        {
            GraphicsPath p = new GraphicsPath();
            p.StartFigure();
            p.AddLine(65f, 62f, 83f, 57f);
            p.AddLine(83f, 57f, 81f, 66f);
            p.AddBezier(81f, 66f, 79f, 72f, 68f, 71f, 69f, 64f);
            p.AddLine(69f, 64f, 65f, 66f);
            p.CloseFigure();
            return p;
        }

        // 浮点圆角路径。不用 UiDraw.RoundedPath（int 量化，面向 UI 缩放）：
        // 图标在 16/20px 下圆角不足 2px，int 取整会明显变形
        private static GraphicsPath RoundedPath(float x, float y, float w, float rad)
        {
            GraphicsPath p = new GraphicsPath();
            float d = rad * 2f;
            p.AddArc(x, y, d, d, 180, 90);
            p.AddArc(x + w - d, y, d, d, 270, 90);
            p.AddArc(x + w - d, y + w - d, d, d, 0, 90);
            p.AddArc(x, y + w - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // ============================ 任务栏时钟 ============================
    internal sealed class ClockForm : Form
    {
        private const int HWND_TOPMOST = -1;
        private const int SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10, SWP_ASYNCWINDOWPOS = 0x4000, SWP_FRAMECHANGED = 0x20;
        private const int EVENT_SYSTEM_FOREGROUND = 0x0003; // 前台窗口切换
        private const int EVENT_OBJECT_REORDER = 0x8004;    // 窗口 Z 序变化
        private const int WINEVENT_OUTOFCONTEXT = 0x0;

        [DllImport("user32.dll")] private static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, int after, int x, int y, int cx, int cy, int flags);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern uint RegisterWindowMessage(string name);
        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr h, int id);

        private delegate void WinEventDelegate(IntPtr hHook, int evt, IntPtr hwnd, int idObject, int idChild, int dwEventThread, int dwmsEventTime);
        [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(int eventMin, int eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, int idProcess, int idThread, int dwFlags);
        [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private static readonly string[] Weekdays = { "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六" };
        // 时钟元素的名字形态随系统版本/语言差异很大，不能锚定开头（internal 供自测回归）：
        //   Win11 zh-CN（时间格式仍为 en-US 区域）：“时钟 5:33 PM\n11/19/2026”（带本地化“时钟”前缀，
        //     实测 26200 显示语言切中文后出现——此前只认“系统时钟”，导致 UIA 匹配失败、
        //     永久退回几何兜底，覆盖窗压住音量/网络图标，正是“切中文后图标重叠”的根源）
        //   Win11 zh-TW：“時鐘 …”同形态（未实测，按对称规则一并放行）
        //   Win11 en-US：“Clock 4:18 AM / 11/6/2026”（带本地化“Clock”前缀，实测 26200 en-US）
        //   Win10 22H2 zh-CN：“系统时钟, 17:22, ?2026/?11/?6”（带“系统时钟”前缀）
        //   Win10 en-US：“System clock, 17:22, 11/6/2026”
        //   早期 Win10 / 时间开头形态：“17:22” “19:06:13 星期一”
        // 故允许可选“Clock/System clock/时钟/系統时钟(繁)/系统时钟”标签和分隔符后接时间；
        // 纯日期/通知文本不匹配
        internal static readonly Regex TimeNameRx = new Regex(
            @"^\s*(?:(?:system\s+)?clock|系统时钟|系統時鐘|时钟|時鐘)?\s*[,,;；]?\s*\d{1,2}:\d{2}",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // 日期行沿用系统短日期格式（与原时钟显示格式一致）
        private readonly string _datePattern = CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern;

        private readonly System.Windows.Forms.Timer _uiTimer = new System.Windows.Forms.Timer();  // 秒级刷新文字
        private readonly System.Windows.Forms.Timer _fitTimer = new System.Windows.Forms.Timer(); // 定期重新定位/保持置顶
        private readonly System.Windows.Forms.Timer _bgTimer = new System.Windows.Forms.Timer();  // 低频任务栏底色采样
        // 保层不用 WinForms 定时器：WM_TIMER 是低优先级消息，点击任务栏的激活事件风暴中
        // 会被饿死。改用后台线程心跳（ElevenClock 同款策略）：每 100ms 把窗口显示出来
        // （无论被什么原因隐藏）并声明置顶。
        private volatile bool _keepTopRunning;

        private Rectangle _nativeRect;   // 系统时钟区域（物理像素）
        private Rectangle _trayRect;     // 任务栏区域
        private DockEdge _dock = DockEdge.Bottom; // 任务栏停靠边（F1，随 EnsureTrayRect 刷新）
        private Color _bg = SystemColors.Control;
        private bool _lightTaskbar = true;
        private string _timeText = "", _dateText = "", _tzText = "", _lastStamp = "";
        private bool _hideDate, _hideTz; // 侧边窄栏放不下的行（F1 宽度自适应；本机时间不上任务栏，见 F2）
        private float _fontScale = 1f, _fontScaleCache = -1f;       // 窄栏时间行缩字号
        private Font _f1, _f2, _f3;
        private ToolTip _tip;            // A2：悬停显示 农历/节日/倒计时
        private string _lastTipText = "";
        private TimeZoneInfo _tz2;       // A3：第二时区
        private string _tz2Id = "";
        private int _fontH = -1;
        private DateTime _lastToggle = DateTime.MinValue;
        private DateTime _panelClosedAt = DateTime.MinValue;
        private CalendarPanel _panel;
        private SettingsForm _settings;                 // C2：设置窗（非模态，单例）
        private DateTime _lastFetchDay = DateTime.MinValue; // B1：每日一次自动更新
        private NotifyIcon _icon;                       // N1：托盘图标（提醒气泡 + 备用菜单入口）
        // 稍后提醒队列（审查 T09）：每条入队独立管理到期时间，后到的通知不会覆盖
        // 先前的待提醒；单一 timer 只负责扫队，不再按气泡标题字符串判定类型
        private sealed class SnoozeEntry { public string Text; public DateTime DueAt; }
        private readonly List<SnoozeEntry> _snoozeQueue = new List<SnoozeEntry>();
        private string _lastSnoozeText = "";            // 最近一条可稍后的提醒内容（点击气泡时入队）
        private bool _lastSnoozable;                    // 最近气泡是否为日程提醒（区别于同步状态等）
        private System.Windows.Forms.Timer _snoozeTimer; // 稍后提醒扫描 timer（10s 一拍，到期逐条重弹）
        private const int HotkeyId = 0xB00C;            // 全局热键 Ctrl+Alt+C
        private const int WM_HOTKEY = 0x0312;
        private DateTime _reminderDay = DateTime.MinValue;
        private List<string> _fired = new List<string>(); // 已提醒过的 "日期|内容"
        private WinEventDelegate _hookProc;  // 保持引用防 GC 回收，否则钩子会失效
        private IntPtr _hookFore = IntPtr.Zero, _hookReorder = IntPtr.Zero;
        private IntPtr _trayHwnd = IntPtr.Zero;
        private readonly uint _msgTaskbarCreated; // explorer 重启广播：托盘图标需重建
        private readonly bool _openPanel;
        private readonly bool _openSettings;
        private readonly bool _openAgendaDemo;
        private readonly bool _openListDemo;
        private readonly bool _openPickerDemo;
        private readonly bool _openDayDetail;

        public ClockForm(bool openPanel, bool openSettings, bool openAgendaDemo, bool openListDemo, bool openPickerDemo, bool openDayDetail)
        {
            _openPanel = openPanel;
            _openSettings = openSettings;
            _openAgendaDemo = openAgendaDemo;
            _openListDemo = openListDemo;
            _openPickerDemo = openPickerDemo;
            _openDayDetail = openDayDetail;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            Icon = AppIcon.Shared;          // Alt-Tab 处显示品牌图标

            Settings.Load(); // 全局设置（settings.ini）
            // 飞书同步（B10）UI 钩子：气泡走 ShowReminder（自动记录通知日志），
            // 日程变更后重载缓存并刷新面板（面板开着时重开一次即生效）
            FeishuSync.Notify = delegate(string title, string text) { ShowReminder(title, text); };
            FeishuSync.ApplyUi = delegate
            {
                AgendaStore.Reload();
                RefreshSettings();
            };
            BuildMenu();
            _tip = new ToolTip { InitialDelay = 400, ReshowDelay = 1000, ShowAlways = true };
            UpdateTime();
            _msgTaskbarCreated = RegisterWindowMessage("TaskbarCreated");

            // N1：托盘图标（提醒气泡、点击气泡打开面板、右键复用主菜单）
            WireTrayIcon();

            _uiTimer.Interval = 200;
            _uiTimer.Tick += delegate { UpdateTime(); };
            _fitTimer.Interval = 4000;
            _fitTimer.Tick += delegate
            {
                FitToNativeClock(Rectangle.Empty);
                if (!TaskbarLayout.PretendDock.HasValue) ReprobeAsync(false); // 失败自动重试/定期刷新
            };
            _bgTimer.Interval = 15000;
            _bgTimer.Tick += delegate { SampleBackgroundAsync(); MaybeDailyFetch(); AgendaStore.CheckExternalChange(); CheckReminders(); FeishuSync.MaybePoll(this); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        // explorer 重启时系统广播 TaskbarCreated：旧托盘图标随之消失且 NotifyIcon
        // 不会自动恢复，必须重建（此前无监听，重启 explorer 后托盘图标永久丢失）。
        // 另处理全局热键 WM_HOTKEY（Ctrl+Alt+C 开/关日历面板）
        protected override void WndProc(ref Message m)
        {
            if (_msgTaskbarCreated != 0 && m.Msg == (int)_msgTaskbarCreated) RecreateTrayIcon();
            else if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HotkeyId) TogglePanel();
            base.WndProc(ref m);
        }

        private void WireTrayIcon()
        {
            _icon = new NotifyIcon();
            _icon.Icon = AppIcon.Shared;
            _icon.Text = Brand.FullName + " · 日历";
            _icon.Visible = true;
            _icon.ContextMenuStrip = ContextMenuStrip;
            _icon.BalloonTipClicked += delegate
            {
                // 日程提醒气泡点击 = 稍后提醒（5 分钟后重弹）；其余气泡打开日历面板。
                // 用显式 snoozable 标记而非标题字符串匹配（审查 T09）
                if (_lastSnoozable) SnoozeReminder();
                else if (_panel == null || _panel.IsDisposed || !_panel.Visible) TogglePanel();
            };
        }

        private void RecreateTrayIcon()
        {
            try
            {
                if (_icon != null) { _icon.Visible = false; _icon.Dispose(); }
            }
            catch { }
            try { WireTrayIcon(); } catch { }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80;        // WS_EX_TOOLWINDOW：不进任务栏/Alt+Tab，Win+D 也不影响
                cp.ExStyle |= 0x8;         // WS_EX_TOPMOST
                cp.ExStyle |= 0x08000000;  // WS_EX_NOACTIVATE：点击不抢焦点
                return cp;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // 先按几何估算立即定位显示（Empty 不入库，仅兜底展示）；实测矩形稍后在
            // 后台线程补一次微调，失败时 fitTimer 周期重试，成功后每 5 分钟刷新
            FitToNativeClock(Rectangle.Empty);
            _uiTimer.Start();
            _fitTimer.Start();
            _bgTimer.Start();
            SampleBackgroundAsync();
            HolidayFeed.LoadCache(); // 离线先用缓存
            MaybeDailyFetch();

            if (!TaskbarLayout.PretendDock.HasValue) // 调试模式（--pretend-dock）跳过实测，纯几何验证
                ReprobeAsync(true);

            // 点击任务栏时 Windows 会把任务栏窗口顶到置顶层最前，盖住本时钟（原生时钟
            // 露出，要等定位定时器 4 秒后才能顶回来）。挂系统事件钩子，前台切换或任务
            // 栏 Z 序变化一到就立刻顶回最上层，让原生时钟来不及露出来。
            _trayHwnd = FindWindow("Shell_TrayWnd", null);
            _hookProc = WinEventProc;
            _hookFore = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _hookProc, 0, 0, WINEVENT_OUTOFCONTEXT);
            _hookReorder = SetWinEventHook(EVENT_OBJECT_REORDER, EVENT_OBJECT_REORDER, IntPtr.Zero, _hookProc, 0, 0, WINEVENT_OUTOFCONTEXT);
            ReapplyHotkey(); // A6：全局热键 Ctrl+Alt+C（设置可关，冲突时静默失败）

            // 保层线程（ElevenClock 同款策略）：每 100ms 把窗口 show 出来（防任何原因
            // 导致的隐藏）并声明置顶。后台线程调度、UI 线程执行，不受消息风暴影响。
            _keepTopRunning = true;
            System.Threading.Thread t = new System.Threading.Thread(KeepTopLoop);
            t.IsBackground = true;
            t.Start();
        }

        private void KeepTopLoop()
        {
            while (_keepTopRunning)
            {
                System.Threading.Thread.Sleep(100);
                try
                {
                    if (!IsHandleCreated) continue;
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (IsDisposed || Disposing || !IsHandleCreated) return;
                        if (!Visible) Show(); // 无论被什么原因隐藏，100ms 内拉回显示
                        AssertTopmost();
                    });
                }
                catch { }
            }
        }

        private void WinEventProc(IntPtr hHook, int evt, IntPtr hwnd, int idObject, int idChild, int dwEventThread, int dwmsEventTime)
        {
            // 前台切换（点任务栏、开关托盘浮层都会触发）或任务栏自身 Z 序变化
            if (evt != EVENT_SYSTEM_FOREGROUND && hwnd != _trayHwnd) return;
            AssertTopmost();
        }

        private void AssertTopmost()
        {
            if (!IsHandleCreated) return;
            // 必须无条件 SetWindowPos：WS_EX_TOPMOST 只是样式位，窗口被任务栏在置顶
            // 层内部压到下面时该位仍为 1，按位判断会永远跳过回顶（实测覆盖层被埋、
            // 原生钟露出）。100ms 轮询的职责就是抢回置顶层内的 Z 序
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_openPanel) TogglePanel();
            if (_openSettings) ShowSettings();
            if (_openAgendaDemo)
            {
                TogglePanel(); // 日程编辑窗视觉测试入口：面板 + 当天编辑器
                if (_panel != null)
                    _panel.OpenAgenda(MainClock.Now.Date);
            }
            if (_openListDemo)
            {
                TogglePanel(); // 近期日程列表视觉测试入口
                if (_panel != null) _panel.ToggleList();
            }
            if (_openPickerDemo)
            {
                TogglePanel(); // 年月选择器视觉测试入口
                if (_panel != null) _panel.OpenPickerDemo();
            }
            if (_openDayDetail)
            {
                TogglePanel(); // 日期详情卡片视觉测试入口（F1）
                if (_panel != null) _panel.OpenCard(MainClock.Now.Date);
            }
            CheckReminders(); // 启动即检查一次当天日程（带时间的到点后由 15s 定时器补发）
            SampleBackgroundAsync(); // 首次显示后立刻按"可见状态"重新采底色（不等 15s 定时器）
        }

        // 全局热键注册（Ctrl+Alt+C，MOD_NOREPEAT）；被其他程序占用时静默跳过
        private void ReapplyHotkey()
        {
            if (!IsHandleCreated) return;
            try { UnregisterHotKey(Handle, HotkeyId); } catch { }
            if (Settings.HotkeyEnabled)
            {
                try { RegisterHotKey(Handle, HotkeyId, 0x1 | 0x2 | 0x4000, (uint)'C'); } catch { } // ALT|CONTROL|NOREPEAT
            }
        }

        // N1：当天日程提醒。无时间的条目合并成一条气泡（启动/跨天首次检查时）；
        // 行首带 HH:mm 的条目到点（可提前 RemindAdvanceMinutes）单独提醒。
        // 跨天重置，重启同日会重发（当作提醒）。
        // 提前 N 天提醒独立扫描（审查 T06：此前"当天无日程"提前 return 会连带跳过它）
        private void CheckReminders()
        {
            try
            {
                DateTime now = MainClock.Now; // 提醒按主时区的"今天/到点"判定（F3）
                DateTime today = now.Date;
                if (today != _reminderDay) { _reminderDay = today; _fired.Clear(); }
                int nowMin = now.Hour * 60 + now.Minute;
                int adv = Math.Max(0, Settings.RemindAdvanceMinutes); // 提前量（A6）
                List<AgendaItem> items = AgendaStore.On(today);
                List<string> banner = new List<string>();
                foreach (AgendaItem it in items)
                {
                    string key = today.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "|" + (it.Time ?? "") + "|" + it.Text;
                    if (_fired.Contains(key)) continue;
                    if (it.Time != null)
                    {
                        string[] hm = it.Time.Split(':');
                        int th, tmin;
                        if (hm.Length != 2 || !int.TryParse(hm[0], out th) || !int.TryParse(hm[1], out tmin))
                            continue; // 时间串不合法不弹（与旧行为一致：仅作为文本显示）
                        int target = th * 60 + tmin - adv;
                        if (nowMin < target) continue; // 还没到点（含提前量）
                        _fired.Add(key);
                        bool early = nowMin < th * 60 + tmin; // 提前量窗口内
                        string text = (adv > 0 && early ? it.Time + " " : "") + it.Text;
                        ShowReminder(adv > 0 && early ? "即将开始 " + it.Time : "日程提醒",
                            text.Length > 180 ? text.Substring(0, 180) : text, true);
                    }
                    else
                    {
                        _fired.Add(key);
                        banner.Add(it.Text);
                    }
                }
                if (banner.Count > 0)
                {
                    string text = banner.Count <= 4 ? string.Join("\n", banner.ToArray())
                        : banner[0] + "\n" + banner[1] + "\n… 共 " + banner.Count + " 项";
                    ShowReminder("今日日程 " + banner.Count + " 项", text.Length > 200 ? text.Substring(0, 200) : text, true);
                }

                // 提前 N 天提醒（A7）：今天恰为目标日前 N 天时弹横幅（"（3 天后）高考"）
                foreach (AgendaItem it in AgendaStore.AdvanceDue(today))
                {
                    string key = today.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "|adv|" + it.AdvanceDays + "|" + it.Text;
                    if (_fired.Contains(key)) continue;
                    _fired.Add(key);
                    ShowReminder("提前提醒", "（" + it.AdvanceDays + " 天后）" + it.Text, true);
                }
            }
            catch { }
        }

        // 稍后提醒：点击日程提醒气泡后 5 分钟重弹同一条内容。
        // 独立队列（审查 T09）：相邻定时提醒分别推迟互不串内容；扫描 timer 10s 一拍
        private void SnoozeReminder()
        {
            if (_lastSnoozeText.Length == 0) return;
            _snoozeQueue.Add(new SnoozeEntry { Text = _lastSnoozeText, DueAt = DateTime.Now.AddMinutes(5) });
            if (_snoozeTimer == null)
            {
                _snoozeTimer = new System.Windows.Forms.Timer();
                _snoozeTimer.Tick += delegate
                {
                    DateTime due = DateTime.Now;
                    List<SnoozeEntry> fired = _snoozeQueue.FindAll(delegate(SnoozeEntry e) { return e.DueAt <= due; });
                    if (fired.Count == 0) return;   // 队列非空但还没到期，继续等下一拍
                    _snoozeQueue.RemoveAll(delegate(SnoozeEntry e) { return e.DueAt <= due; });
                    foreach (SnoozeEntry e in fired) ShowReminder("稍后提醒", e.Text, true);
                    if (_snoozeQueue.Count == 0) _snoozeTimer.Stop();
                };
            }
            if (!_snoozeTimer.Enabled) { _snoozeTimer.Interval = 10000; _snoozeTimer.Start(); }
        }

        private void ShowReminder(string title, string text)
        {
            ShowReminder(title, text, false);
        }

        // snoozable=true 的气泡（日程提醒类）点击后可"稍后"；同步状态等通知不进入该语义
        private void ShowReminder(string title, string text, bool snoozable)
        {
            _lastSnoozeText = snoozable ? text : "";
            _lastSnoozable = snoozable;
            // 提醒历史（勿扰模式下横幅不弹，但通知中心/此日志可查）
            try
            {
                File.AppendAllText(Path.Combine(AgendaStore.DataDir, "reminder-log.txt"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + title + "] " + text.Replace("\n", " / ") + "\r\n");
            }
            catch { }
            try
            {
                _icon.BalloonTipTitle = title;
                _icon.BalloonTipIcon = ToolTipIcon.Info;
                _icon.BalloonTipText = text;
                _icon.ShowBalloonTip(6000);
            }
            catch { }
        }

        // N1：托盘图标——见 AppIcon（刻豆折角豆子，多尺寸 ICO）

        // B1：每个自然日自动拉一次假日数据（后台线程，失败静默）。
        // "今天"用主时区判定（与日历面板/提醒一致；本机时区≠主时区跨日时不误判）
        private void MaybeDailyFetch()
        {
            if (!Settings.AutoFetchHolidays) return;
            DateTime today = MainClock.Now.Date;
            if (_lastFetchDay == today) return;
            _lastFetchDay = today;
            HolidayFeed.FetchAsync(null);
        }

        // C2：设置窗（非模态单例——模态会卡住 UI 线程上的秒级时钟刷新）
        private void ShowSettings()
        {
            HideTip(); // 设置窗盖住时钟上方区域，先收掉悬停提示避免叠在设置窗上
            if (_settings == null || _settings.IsDisposed)
            {
                _settings = new SettingsForm(this);
                _settings.Show();
            }
            else
            {
                _settings.Activate();
            }
        }

        // ---- 定位：找到系统时钟并覆盖 ----

        // 供设置窗「时钟」页调用：重新对位覆盖窗并重探任务栏（原右键菜单「重新校准位置」）
        internal void Recalibrate()
        {
            FitToNativeClock(Rectangle.Empty);
            ReprobeAsync(true);
        }

        // r 为空时使用缓存位置或几何估算
        private void FitToNativeClock(Rectangle r)
        {
            EnsureTrayRect();
            if (TaskbarLayout.PretendDock.HasValue) r = GeometricGuess(); // 调试模式：纯几何定位，不用 UIA 实测
            else if (r.IsEmpty) r = _nativeRect.IsEmpty ? GeometricGuess() : _nativeRect;
            else _nativeRect = r;
            if (r.IsEmpty || _trayRect.IsEmpty) return;

            bool vertical = _dock == DockEdge.Left || _dock == DockEdge.Right;
            // 侧边窄栏的可用宽度；Win11 水平停靠同样限宽——上限=原生钟左缘到屏幕右缘
            // （内容过宽时向右扩盖铃带、不压左侧图标，见 FitTarget；放不下先缩字号/藏行）
            int maxW;
            if (vertical) maxW = _trayRect.Width - 6;
            else if (!TaskbarLayout.Win10StyleTaskbar)
                maxW = Math.Max(60, (_trayRect.Right - 2) - (r.Left - 4));
            else maxW = int.MaxValue;

            // F1：窄栏宽度自适应——放不下的行隐藏（时间行必须保留），仍超宽则缩字号。
            // 缩字号/藏行的宽度阈值留白必须与下方 w 的 +16 完全一致：FitTarget 左移钳制的
            // 容纳上限恰为 maxW（=屏幕右缘-2 减 原生钟左缘-4），若阈值用更小的 +14，
            // 末轮字号可能比预算宽 2px，左移被拒回退右锚，正好压住音量按钮
            // （实测 26200 zh-CN：s1=100 时 114≤115 过检 → w=116 被拒 → 左缘 1764 压音量）。
            const int Pad = 16;
            int h = r.Height + 4;
            if (!vertical) h = Math.Min(h, _trayRect.Height - 2); // Win11 原生钟矩形=任务栏全高，+4 会顶出屏幕下缘
            _hideDate = _hideTz = false;
            _fontScale = 1f;
            RecalcFonts(h, 1f);
            Size s1 = TextRenderer.MeasureText(_timeText, _f1);
            while (s1.Width + Pad > maxW && _fontScale > 0.55f)
            {
                _fontScale = Math.Max(0.55f, _fontScale - 0.08f);
                RecalcFonts(h, _fontScale);
                s1 = TextRenderer.MeasureText(_timeText, _f1);
            }
            Size s2 = TextRenderer.MeasureText(_dateText, _f2);
            Size s4 = TextRenderer.MeasureText(_tzText, _f3);
            if (_dateText.Length > 0 && s2.Width + Pad > maxW) _hideDate = true;
            if (_tzText.Length > 0 && s4.Width + Pad > maxW) _hideTz = true;

            int w = Math.Max(r.Width + 10,
                Math.Max(Math.Max(s1.Width, _hideDate ? 0 : s2.Width), _hideTz ? 0 : s4.Width) + Pad);
            if (vertical)
            {
                // 侧边栏有多行叠放时按需加高（钳在任务栏内）
                int total = 0, lines = 0;
                if (s1.Height > 0) { total += s1.Height + 1; lines++; }
                if (_dateText.Length > 0 && !_hideDate) { total += s2.Height + 1; lines++; }
                if (_tzText.Length > 0 && !_hideTz) { total += s4.Height + 1; lines++; }
                if (lines > 0) total -= 1;
                h = Math.Max(h, Math.Min(total + 4, _trayRect.Height - 8));
            }

            var target = TaskbarLayout.FitTarget(r, _trayRect, _dock, w, h, TaskbarLayout.Win10StyleTaskbar);
            if (Bounds != target) { Bounds = target; Invalidate(); }
            if (IsHandleCreated) AssertTopmost();
        }

        // 刷新任务栏矩形与停靠边（FindWindow/GetWindowRect 很快，可在 UI 线程调用；
        // explorer 重启、用户挪任务栏后 fitTimer 4 秒内自动跟上）
        private void EnsureTrayRect()
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return;
            _trayHwnd = tray;
            RECT tr;
            GetWindowRect(tray, out tr);
            _trayRect = Rectangle.FromLTRB(tr.Left, tr.Top, tr.Right, tr.Bottom);
            _dock = TaskbarLayout.PretendDock ?? TaskbarLayout.Detect(_trayRect, Screen.PrimaryScreen.Bounds);
        }

        // 仅在 UI 线程调用：后台线程实测系统时钟矩形（Win32 类名路径优先，UIA 兜底）。
        // 旧版只在启动时探测一次，失败（如 UIA 阻塞超时、时钟名不认识）就永远停在
        // 几何兜底上——Win10 zh-CN 下兜底整体右偏、原生钟半截外露，因此这里：
        //   未实测到矩形时每 4 秒重试；实测到后每 5 分钟刷新一次（随日期文字变宽、
        //   explorer 重启、用户挪任务栏等自动跟上）。force=true 忽略节流立即探测。
        //   上一轮还没返回（UIA 阻塞）就不再排队，防止线程池堆积。
        private DateTime _lastProbeAt = DateTime.MinValue;
        private int _probeInFlight;

        private void ReprobeAsync(bool force)
        {
            DateTime now = DateTime.UtcNow;
            if (!force && (now - _lastProbeAt).TotalSeconds < (_nativeRect.IsEmpty ? 4 : 300)) return;
            if (System.Threading.Interlocked.CompareExchange(ref _probeInFlight, 1, 0) != 0) return;
            _lastProbeAt = now;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Rectangle r = TryWin32ClockRect();
                    if (r.IsEmpty) r = TryUiaRect();
                    if (!r.IsEmpty && IsHandleCreated)
                        BeginInvoke((MethodInvoker)delegate { FitToNativeClock(r); });
                }
                finally { System.Threading.Interlocked.Exchange(ref _probeInFlight, 0); }
            });
        }

        // 仅在后台线程调用：Win10 原生任务栏的经典定位——Shell_TrayWnd → TrayNotifyWnd →
        // TrayClockWClass。窗口类名不随语言/主题变化，比 UIA 又快又稳（实测 Win10 22H2 zh-CN、
        // DPI 150% 命中且矩形与 UIA 完全一致）；Win11 无 TrayClockWClass（时钟是 XAML 元素），
        // 返回空、由 UIA 接手。ExplorerPatcher 装的 Win10 式任务栏同样有该类，也能命中。
        private Rectangle TryWin32ClockRect()
        {
            try
            {
                IntPtr tray = FindWindow("Shell_TrayWnd", null);
                if (tray == IntPtr.Zero) return Rectangle.Empty;
                IntPtr notify = FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", null);
                if (notify == IntPtr.Zero) return Rectangle.Empty;
                IntPtr clock = FindWindowEx(notify, IntPtr.Zero, "TrayClockWClass", null);
                if (clock == IntPtr.Zero) return Rectangle.Empty;
                RECT cr;
                if (!GetWindowRect(clock, out cr)) return Rectangle.Empty;
                Rectangle r = Rectangle.FromLTRB(cr.Left, cr.Top, cr.Right, cr.Bottom);
                if (r.Width <= 0 || r.Height <= 0) return Rectangle.Empty;
                return r;
            }
            catch { return Rectangle.Empty; }
        }

        // 仅在后台线程调用：用 UI Automation 在任务栏里找时钟元素（名字为时间形态、位于托盘区，
        // 匹配规则见 TimeNameRx——Win10 22H2 zh-CN 的名字带“系统时钟”前缀，不以时间开头）。
        // F1：过滤条件按停靠轴向泛化——水平停靠时钟贴任务栏右端，垂直停靠时钟贴底端。
        // 注意：explorer 偶尔会让 UIA 调用长时间阻塞，绝不能在 UI 线程上执行；
        // 阻塞只会卡住这个后台线程，不影响小程序正常显示。
        private Rectangle TryUiaRect()
        {
            try
            {
                IntPtr tray = FindWindow("Shell_TrayWnd", null);
                if (tray == IntPtr.Zero) return Rectangle.Empty;

                RECT tr;
                GetWindowRect(tray, out tr);
                Rectangle trayRect = Rectangle.FromLTRB(tr.Left, tr.Top, tr.Right, tr.Bottom);
                if (trayRect.IsEmpty) return Rectangle.Empty;
                DockEdge dock = TaskbarLayout.PretendDock ??
                    TaskbarLayout.Detect(trayRect, Screen.PrimaryScreen.Bounds);
                bool vertical = dock == DockEdge.Left || dock == DockEdge.Right;

                AutomationElement root = AutomationElement.FromHandle(tray);
                if (root == null) return Rectangle.Empty;
                AutomationElementCollection els = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                Rectangle best = Rectangle.Empty;
                int bestEnd = int.MinValue; // 水平停靠比右缘，垂直停靠比下缘
                foreach (AutomationElement el in els)
                {
                    try
                    {
                        string n = el.Current.Name;
                        if (string.IsNullOrEmpty(n) || !TimeNameRx.IsMatch(n)) continue;
                        System.Windows.Rect br = el.Current.BoundingRectangle;
                        if (br.IsEmpty) continue;
                        if (vertical)
                        {
                            if (br.Bottom < trayRect.Bottom - 320) continue;
                            if (br.Left < trayRect.Left - 4 || br.Right > trayRect.Right + 4) continue;
                            if (br.Bottom > bestEnd)
                            {
                                bestEnd = (int)br.Bottom;
                                best = Rectangle.Truncate(new RectangleF((float)br.X, (float)br.Y, (float)br.Width, (float)br.Height));
                            }
                        }
                        else
                        {
                            if (br.Right < trayRect.Right - 320) continue;
                            if (br.Top < trayRect.Top - 4 || br.Bottom > trayRect.Bottom + 4) continue;
                            if (br.Right > bestEnd)
                            {
                                bestEnd = (int)br.Right;
                                best = Rectangle.Truncate(new RectangleF((float)br.X, (float)br.Y, (float)br.Width, (float)br.Height));
                            }
                        }
                    }
                    catch { }
                }
                return best;
            }
            catch { return Rectangle.Empty; }
        }

        // 实测（Win32/UIA）不可用时的兜底：按任务栏几何位置估算时钟区域（F1：按停靠边分派）
        private Rectangle GeometricGuess()
        {
            if (_trayRect.IsEmpty) return Rectangle.Empty;
            return TaskbarLayout.GuessClockRect(_trayRect, _dock, TaskbarLayout.Win10StyleTaskbar);
        }

        // ---- 外观 ----

        private void RecalcFonts(int h, float scale)
        {
            if (h == _fontH && scale == _fontScaleCache && _f1 != null) return;
            _fontH = h;
            _fontScaleCache = scale;
            if (_f1 != null) _f1.Dispose();
            if (_f2 != null) _f2.Dispose();
            if (_f3 != null) _f3.Dispose();
            // 窄栏缩字号（F1）：scale<1 时下限放宽到 7px，否则维持原下限
            int min1 = scale < 1f ? 7 : 10, min2 = scale < 1f ? 6 : 8, min3 = scale < 1f ? 5 : 7;
            _f1 = new Font("Segoe UI", Math.Max(min1, (int)Math.Round(h * 0.30f * scale)), FontStyle.Regular, GraphicsUnit.Pixel);
            _f2 = new Font("Segoe UI", Math.Max(min2, (int)Math.Round(h * 0.22f * scale)), FontStyle.Regular, GraphicsUnit.Pixel);
            _f3 = new Font("Segoe UI", Math.Max(min3, (int)Math.Round(h * 0.17f * scale)), FontStyle.Regular, GraphicsUnit.Pixel);
        }

        // 任务栏底色采样：在后台线程用 CopyFromScreen 抓取任务栏像素条，取"均匀条"
        // （条内极差小 = 无图标/边框/窗口干扰）的平均色作为背景。
        // 两条铁律：
        //  1. 优先在紧贴任务栏上/下边缘的细条采样——托盘图标都画在垂直居中一带，
        //     贴边细条永远没有图标；旧版在垂直中线采样，图标密集时众数被带偏成
        //     深色，覆盖窗就"变黑"了。
        //  2. 干扰判定用"条内极差"，不能用"量化众数占比"：任务栏是 Mica 半透明
        //     材质，颜色随壁纸横向缓慢渐变，8 级量化会把渐变切进相邻桶、众数占比
        //     被稀释到阈值以下（实测只剩 52%），导致所有候选被误判失败、退回注册
        //     表兜底色，时钟底色变成刺眼的纯白。极差判定对渐变免疫。
        // 全部失败时退回注册表系统主题对应的任务栏标准色。
        // 注意：绝不能在 UI 线程逐点 GetPixel，会卡住界面。
        private void SampleBackgroundAsync()
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return;
            RECT tr;
            GetWindowRect(tray, out tr);
            bool vertical = TaskbarLayout.PretendDock.HasValue
                ? TaskbarLayout.PretendDock.Value == DockEdge.Left || TaskbarLayout.PretendDock.Value == DockEdge.Right
                : tr.Right - tr.Left < tr.Bottom - tr.Top;
            int trShort = vertical ? tr.Right - tr.Left : tr.Bottom - tr.Top;
            if (trShort < 20) return;
            // 任务栏自动隐藏收起后坐标已移出屏幕，采样会抓到无关窗口（如深色终端），直接跳过
            Rectangle screen = Screen.PrimaryScreen.Bounds;
            if (tr.Top >= screen.Bottom || tr.Bottom <= screen.Top || tr.Left >= screen.Right || tr.Right <= screen.Left) return;
            bool vis = IsHandleCreated && Visible;
            int wl = vis ? Bounds.Left : 0, wrt = vis ? Bounds.Right : 0;
            int wt = vis ? Bounds.Top : 0, wb = vis ? Bounds.Bottom : 0;

            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                Action<Color> apply = delegate(Color c)
                {
                    if (IsHandleCreated)
                        BeginInvoke((MethodInvoker)delegate { ApplyBackground(c); });
                };

                Color col;
                if (!vertical)
                {
                    // 水平停靠（顶/底）：贴上/下边缘横条 + 沿中线从时钟往左横扫（原逻辑）
                    int off = Math.Max(5, Math.Min(10, trShort / 8)); // 贴边 5~10px：避开顶/底边框线与图标带
                    int yb = tr.Bottom - off, yt = tr.Top + off, ym = tr.Top + (tr.Bottom - tr.Top) / 2;
                    int[][] xsNear =
                    {
                        new[] { wl - 90, wl - 6 },       // 本窗口左侧附近（Mica 横向渐变时这里最接近）
                        new[] { wl - 180, wl - 90 },     // 稍远一点的左侧
                        new[] { wrt + 4, tr.Right - 8 }, // 右侧缝隙（避开最右"显示桌面"细条）
                    };
                    // 1) 上/下贴边细条（永远没有图标，最可靠）
                    foreach (int y in new[] { yb, yt })
                    {
                        if (y <= screen.Top || y >= screen.Bottom) continue;
                        foreach (int[] s in xsNear)
                        {
                            int x0 = Math.Max(tr.Left + 2, s[0]);
                            int x1 = Math.Min(tr.Right - 8, s[1]);
                            if (x1 - x0 + 1 < 30) continue;
                            if (TrySampleStrip(x0, y, x1 - x0 + 1, 1, out col)) { apply(col); return; }
                        }
                    }
                    // 2) 垂直中线从时钟往左按 48px 步进扫描（同一水平线的 Mica 色最一致；
                    //    有图标/按钮的条极差巨大自动跳过，扫到第一个均匀条为止）
                    if (ym > screen.Top && ym < screen.Bottom)
                    {
                        for (int x1 = Math.Min(wl - 6, tr.Right - 8); x1 > tr.Left + 60; x1 -= 48)
                        {
                            int x0 = Math.Max(tr.Left + 2, x1 - 48);
                            if (TrySampleStrip(x0, ym, x1 - x0 + 1, 1, out col)) { apply(col); return; }
                        }
                    }
                }
                else
                {
                    // 垂直停靠（左/右，F1）：贴左/右边缘竖条 + 沿水平中线从时钟往上竖扫，
                    // 与水平逻辑轴对称——图标带都在截面的中部，贴边条永远没有图标
                    int off = Math.Max(5, Math.Min(10, trShort / 8));
                    int xr = tr.Right - off, xl = tr.Left + off, xm = tr.Left + (tr.Right - tr.Left) / 2;
                    int[][] ysNear =
                    {
                        new[] { wt - 90, wt - 6 },       // 本窗口上方附近（Mica 纵向渐变时这里最接近）
                        new[] { wt - 180, wt - 90 },     // 稍远一点的上方
                        new[] { wb + 4, tr.Bottom - 8 }, // 下方缝隙
                    };
                    foreach (int x in new[] { xl, xr })
                    {
                        if (x <= screen.Left || x >= screen.Right) continue;
                        foreach (int[] s in ysNear)
                        {
                            int y0 = Math.Max(tr.Top + 2, s[0]);
                            int y1 = Math.Min(tr.Bottom - 8, s[1]);
                            if (y1 - y0 + 1 < 30) continue;
                            if (TrySampleStrip(x, y0, 1, y1 - y0 + 1, out col)) { apply(col); return; }
                        }
                    }
                    if (xm > screen.Left && xm < screen.Right)
                    {
                        for (int y1 = Math.Min(wt - 6, tr.Bottom - 8); y1 > tr.Top + 60; y1 -= 48)
                        {
                            int y0 = Math.Max(tr.Top + 2, y1 - 48);
                            if (TrySampleStrip(xm, y0, 1, y1 - y0 + 1, out col)) { apply(col); return; }
                        }
                    }
                }
                // 3) 采样全部失败（如截屏被策略阻挡）时按系统主题取标准任务栏色
                apply(ThemeBaseColor());
            });
        }

        // 读注册表系统主题（SystemUsesLightTheme），返回对应的任务栏标准底色（采样失败时兜底）
        private static Color ThemeBaseColor()
        {
            bool light = true;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k != null ? k.GetValue("SystemUsesLightTheme") : null;
                    if (v is int) light = (int)v == 1;
                }
            }
            catch { }
            return light ? Color.FromArgb(243, 243, 243) : Color.FromArgb(32, 32, 32);
        }

        // 采样一条 w×h 像素细条（水平停靠 w>1,h=1；垂直停靠 w=1,h>1）：条内颜色
        // 极差 ≤20 视为"均匀"（没有图标/边框线/窗口边缘等干扰），输出条内平均色。
        // Mica 渐变在几十 px 内变化只有几个色阶，极差判定完全免疫；
        // 而穿过图标的条极差动辄 200+，必然被拒。
        private static bool TrySampleStrip(int x0, int y0, int w, int h, out Color col)
        {
            col = Color.Empty;
            try
            {
                int minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0;
                long sumR = 0, sumG = 0, sumB = 0;
                int n = w * h;
                using (var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                        g.CopyFromScreen(x0, y0, 0, 0, new Size(w, h));
                    var bd = bmp.LockBits(new Rectangle(0, 0, w, h),
                        System.Drawing.Imaging.ImageLockMode.ReadOnly,
                        System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    var buf = new int[n];
                    Marshal.Copy(bd.Scan0, buf, 0, n);
                    bmp.UnlockBits(bd);
                    foreach (int px in buf)
                    {
                        int r = (px >> 16) & 255, gg = (px >> 8) & 255, b = px & 255;
                        if (r < minR) minR = r;
                        if (r > maxR) maxR = r;
                        if (gg < minG) minG = gg;
                        if (gg > maxG) maxG = gg;
                        if (b < minB) minB = b;
                        if (b > maxB) maxB = b;
                        sumR += r; sumG += gg; sumB += b;
                    }
                }
                int range = Math.Max(maxR - minR, Math.Max(maxG - minG, maxB - minB));
                if (range > 20) return false; // 条内有干扰，不可信
                col = Color.FromArgb((int)(sumR / n), (int)(sumG / n), (int)(sumB / n));
                return true;
            }
            catch { return false; }
        }

        private void ApplyBackground(Color col)
        {
            if (col == _bg) return;
            _bg = col;
            BackColor = col;
            double lum = 0.299 * col.R + 0.587 * col.G + 0.114 * col.B;
            _lightTaskbar = lum > 140;
            Invalidate();
        }

        // ---- 时间文字 ----

        private void UpdateTime()
        {
            DateTime now = MainClock.Now; // F3：任务栏时钟显示主时区时间
            string stamp = now.ToString("yyyyMMddHHmmss");
            if (stamp == _lastStamp) return;
            _lastStamp = stamp;

            // A1：时间行格式——自定义格式串 > 系统 12/24 小时制预设（原为固定 24 小时制，
            // en-US 系统下与原生钟"4:18 PM"形态不一致且更宽）
            string tf = Settings.CustomTimeFormat;
            if (tf == null || tf.Length == 0)
            {
                string sys = CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern;
                tf = Settings.ShowSeconds
                    ? (sys.Contains("ss") ? sys
                        : sys.Contains("tt") ? sys.Replace(" tt", ":ss tt")
                        : sys + ":ss")
                    : sys;
            }
            string t;
            try { t = now.ToString(tf); }
            catch { t = now.ToString("HH:mm:ss"); }
            if (Settings.ShowWeekday) t += "  " + Weekdays[(int)now.DayOfWeek];
            _timeText = t;
            _dateText = Settings.ShowDateLine ? now.ToString(_datePattern) : "";
            // F2：本机时间不上任务栏（字号太小看不清）——悬停提示与日历面板展示
            _tzText = Settings.ShowSecondClock ? SecondClockText() : "";
            UpdateTip(now);
            Invalidate();
        }

        // A3：第二时区行 "标签 HH:mm"
        private string SecondClockText()
        {
            try
            {
                if (_tz2 == null || _tz2Id != Settings.SecondTzId)
                {
                    _tz2 = TimeZoneInfo.FindSystemTimeZoneById(Settings.SecondTzId);
                    _tz2Id = Settings.SecondTzId;
                }
                string label = Settings.SecondTzLabel.Length > 0 ? Settings.SecondTzLabel : Settings.SecondTzId;
                return label + " " + TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _tz2).ToString("HH:mm");
            }
            catch { return Settings.SecondTzLabel + " --:--"; }
        }

        // A2：悬停时钟气泡 = 完整日期 + 农历干支 + 今日节日/节气 + 假期倒计时；
        // 内容只按分钟变化刷新，避免每秒重置气泡
        private void UpdateTip(DateTime now)
        {
            string text = BuildTipText(now);
            if (text == _lastTipText) return;
            _lastTipText = text;
            _tip.SetToolTip(this, text);
        }

        // 弹出菜单/面板/设置窗前收掉悬停提示：这些弹层都盖在时钟上方区域，
        // tooltip 不主动隐藏时会叠在其上互相遮挡
        private void HideTip()
        {
            if (_tip != null) _tip.Hide(this);
        }

        private string BuildTipText(DateTime now)
        {
            CalendarData.DayInfo di = CalendarData.Get(now);
            List<string> lines = new List<string>();
            lines.Add(now.ToString("yyyy年M月d日 ") + Weekdays[(int)now.DayOfWeek]);
            string info = "农历 " + di.LunarFullText + " · " + di.GanZhiYear + di.Animal + "年 · "
                + di.GanZhiMonth + "月 · " + di.GanZhiDay + "日";
            if (di.Badge != null) info += "　" + di.Badge;
            lines.Add(info);
            if (di.Festival != null) lines.Add("今天 " + di.Festival);
            else if (di.TermName != null) lines.Add("今天 " + di.TermName);
            DateTime hd; string hn;
            if (CalendarData.NextFestival(now.Date, out hd, out hn))
            {
                int cd = (int)(hd - now.Date).TotalDays;
                lines.Add(cd == 0 ? "今天 " + hn : "距 " + hn + " 还有 " + cd + " 天");
            }
            DateTime td; string tn;
            if (CalendarData.NextTerm(now.Date, out td, out tn) && td > now.Date) // 今日节气已在上面，避免重复
                lines.Add("距 " + tn + " 还有 " + (int)(td - now.Date).TotalDays + " 天");
            string season = CalendarData.SanFu(now.Date) ?? CalendarData.ShuJiu(now.Date);
            if (season != null) lines.Add(season);
            else
            {
                string hou = CalendarData.Hou(now.Date);
                if (hou != null) lines.Add("物候 · " + hou);
            }
            if (LocalClock.Enabled) lines.Add(LocalClock.PanelText); // F2：本机时间
            return string.Join("\n", lines.ToArray());
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Color c1 = _lightTaskbar ? Color.FromArgb(26, 26, 26) : Color.FromArgb(242, 242, 242);
            Color c2 = _lightTaskbar ? Color.FromArgb(96, 96, 96) : Color.FromArgb(197, 197, 197);

            // 行集合按设置动态组装（A1/A3）：时间行 + 日期行 + 第二时区行，
            // 整体垂直居中；侧边窄栏放不下的行已由 FitToNativeClock 置隐藏标记（F1）。
            // 本机时间不上任务栏（F2）——字号太小看不清，悬停提示/日历面板展示。
            List<Line> ls = new List<Line>();
            if (_timeText.Length > 0) ls.Add(new Line(_timeText, _f1, c1));
            if (_dateText.Length > 0 && !_hideDate) ls.Add(new Line(_dateText, _f2, c2));
            if (_tzText.Length > 0 && !_hideTz) ls.Add(new Line(_tzText, _f3, c2));

            int total = 0;
            foreach (Line ln in ls) total += TextRenderer.MeasureText(ln.Text, ln.Font).Height + 1;
            if (ls.Count > 0) total -= 1;
            int padX = 7;
            int y = Math.Max(1, (ClientSize.Height - total) / 2);
            foreach (Line ln in ls)
            {
                Size sz = TextRenderer.MeasureText(ln.Text, ln.Font);
                TextRenderer.DrawText(g, ln.Text, ln.Font,
                    new Rectangle(padX, y, ClientSize.Width - padX - 2, sz.Height), ln.Color,
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine);
                y += sz.Height + 1;
            }

            base.OnPaint(e);
        }

        private struct Line
        {
            public string Text; public Font Font; public Color Color;
            public Line(string t, Font f, Color c) { Text = t; Font = f; Color = c; }
        }

        // 设置窗保存后调用：重置缓存并立即刷新
        public void RefreshSettings()
        {
            _tz2 = null; _tz2Id = "";
            _lastStamp = ""; // 强制 UpdateTime 重算文本
            UpdateTime();
            Invalidate();
            ReapplyHotkey(); // 热键开关即时生效
            // 主题/强调色在面板构造时读取：面板开着时关掉重开一次立即生效（原"下次打开才生效"）
            if (_panel != null && !_panel.IsDisposed && _panel.Visible)
            {
                _panel.Close();
                _panelClosedAt = DateTime.MinValue; // 绕过 600ms 防抖，允许立即重开
                TogglePanel();
            }
        }

        // ---- 交互 ----

        // 点击行为分派（A6）：左键/中键各自映射到 面板/设置/新建日程/无操作
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left)
            {
                if ((DateTime.Now - _lastToggle).TotalMilliseconds > 600)
                {
                    _lastToggle = DateTime.Now;
                    DispatchClick(Settings.ClickActionLeft);
                }
            }
            else if (e.Button == MouseButtons.Middle)
            {
                DispatchClick(Settings.ClickActionMiddle);
            }
        }

        private void DispatchClick(int action)
        {
            switch (action)
            {
                case 1: ShowSettings(); break;
                case 2: QuickNewAgenda(); break;
                case 3: break; // 无操作
                default: TogglePanel(); break;
            }
        }

        // 中键/快捷新建日程：面板未开先开，再弹当天的日程编辑窗
        private void QuickNewAgenda()
        {
            if (_panel == null || _panel.IsDisposed || !_panel.Visible)
            {
                _lastToggle = DateTime.Now;
                TogglePanel();
            }
            if (_panel != null && !_panel.IsDisposed && _panel.Visible)
                _panel.OpenAgenda(MainClock.Now.Date);
        }

        // 左键 = 打开/关闭日历面板
        private void TogglePanel()
        {
            if (_panel != null && !_panel.IsDisposed && _panel.Visible)
            {
                _panel.Close();
                return;
            }
            // 点击时钟的瞬间，面板可能先因"失焦自动关闭"关掉、随后本点击又把它
            // 重新打开，导致看起来永远关不掉；忽略紧随关闭之后的这次点击。
            if ((DateTime.Now - _panelClosedAt).TotalMilliseconds < 600) return;
            HideTip(); // 面板盖住时钟上方区域，先收掉悬停提示避免叠在面板上
            _panel = new CalendarPanel();
            _panel.FormClosed += delegate { _panelClosedAt = DateTime.Now; };
            _panel.Show();
            _panel.Activate();
            // 时钟本体是"不抢焦点"窗口（WS_EX_NOACTIVATE），点它不会改变前台焦点，
            // 面板的 Activate 可能被系统拒绝 → 面板开着但没有键盘焦点，滚轮翻月/Esc
            // 全部失效。这里显式把前台焦点交给面板（与系统日历 Win+N 弹出行为一致）。
            SetForegroundWindow(_panel.Handle);
        }

        private ToolStripMenuItem _miAutoStart;

        private void BuildMenu()
        {
            var miSettings = new ToolStripMenuItem("设置…");
            miSettings.Click += delegate { ShowSettings(); };

            var miPanel = new ToolStripMenuItem("打开日历面板");
            miPanel.Click += delegate { TogglePanel(); };

            // A6：直跳 Windows 日期时间设置（ElevenClock 同款入口；设置窗「时钟」页也有同款行）
            var miTimeSettings = new ToolStripMenuItem("打开系统时间设置");
            miTimeSettings.Click += delegate
            {
                try { Process.Start("ms-settings:dateandtime"); }
                catch { try { Process.Start("control", "timedate.cpl"); } catch { } }
            };

            _miAutoStart = new ToolStripMenuItem("开机自启") { CheckOnClick = true, Checked = IsAutoStart() };
            _miAutoStart.Click += delegate { SetAutoStart(_miAutoStart.Checked); };

            var miExit = new ToolStripMenuItem("退出（恢复系统时钟）");
            miExit.Click += delegate { Close(); };

            var menu = new ContextMenuStrip();
            menu.Items.Add(miSettings);
            menu.Items.Add(miPanel);
            menu.Items.Add(miTimeSettings);
            menu.Items.Add(_miAutoStart);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miExit);
            // 精简：节假日配置与日程管理在设置窗（结构化弹窗编辑），重新校准位置在设置窗「时钟」页
            ContextMenuStrip = menu;
            // 菜单弹出（右键/Shift+F10）前收掉悬停提示：tooltip 不会随弹层自动隐藏，
            // 会一直叠在菜单文字上（提示气泡与菜单互相遮挡）
            menu.Opened += delegate { HideTip(); };
        }

        // ---- 开机自启（HKCU Run，无需管理员）----

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunName = "ChinaClock";

        internal static bool IsAutoStart()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunName) != null;
        }

        internal static void SetAutoStart(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(RunName, false);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("设置开机自启失败：" + ex.Message, Brand.DisplayName,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _uiTimer.Stop();
            _fitTimer.Stop();
            _bgTimer.Stop();
            _keepTopRunning = false;
            try { UnregisterHotKey(Handle, HotkeyId); } catch { }
            if (_snoozeTimer != null) { _snoozeTimer.Stop(); _snoozeTimer.Dispose(); _snoozeTimer = null; }
            if (_hookFore != IntPtr.Zero) UnhookWinEvent(_hookFore);
            if (_hookReorder != IntPtr.Zero) UnhookWinEvent(_hookReorder);
            _hookProc = null;
            if (_panel != null && !_panel.IsDisposed) _panel.Close();
            if (_tip != null) _tip.Dispose();
            if (_icon != null) { _icon.Visible = false; _icon.Dispose(); }
            if (_f1 != null) _f1.Dispose();
            if (_f2 != null) _f2.Dispose();
            if (_f3 != null) _f3.Dispose();
            base.OnFormClosed(e);
        }
    }
}
