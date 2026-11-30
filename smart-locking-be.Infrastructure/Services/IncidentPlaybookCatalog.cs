using smart_locking_be.Application.DTOs.Incidents;
using smart_locking_be.Domain.Enums;

namespace smart_locking_be.Infrastructure.Services;

/// <summary>
/// Chuẩn hóa phân loại sự cố, chế độ xử lý (từ xa / tại tủ) và quy trình gợi ý (playbook) cho từng loại sự cố.
/// </summary>
internal static class IncidentPlaybookCatalog
{
    public sealed record CategoryDefinition(
        string Category,
        string CanonicalType,
        string Label,
        IncidentHandlingMode HandlingMode,
        bool DefaultRequiresSiteVisit,
        string Summary,
        IReadOnlyList<IncidentPlaybookStepDto> Steps);

    private static readonly CategoryDefinition[] Definitions =
    [
        new(
            "CannotOpenCompartment",
            "Compartment",
            "Không mở được ngăn / Kẹt cửa",
            IncidentHandlingMode.RemoteThenOnSite,
            false,
            "Thử mở khóa khẩn cấp từ xa nếu tủ trực tuyến; nếu thất bại hoặc cửa kẹt cơ khí, nhân viên vận hành tiếp nhận và bấm Bắt đầu đến tủ để hỗ trợ trực tiếp.",
            [
                new(1, "Kiểm tra kết nối & trạng thái ngăn", "Xem tủ có đang Online và ngăn có đang ở trạng thái bất thường không."),
                new(2, "Thử mở khóa khẩn cấp từ xa", "Nếu tủ đang Online và có mã ngăn, thử lệnh Mở khóa khẩn cấp trước."),
                new(3, "Tự xuất phát hoặc xếp lịch tới tủ", "Nếu mở từ xa thất bại hoặc cửa kẹt cơ khí, tiếp nhận sự cố rồi bấm Bắt đầu đến tủ và chọn giờ dự kiến (hoặc Yêu cầu đến tủ nếu chỉ xếp hàng chờ; Admin chỉ điều phối lại khi cần)."),
                new(4, "Xác nhận tại hiện trường & đóng sự cố", "Kiểm tra cơ khí/cảm biến cửa, hỗ trợ lấy hoặc gửi hàng rồi đánh dấu đã giải quyết.")
            ]),
        new(
            "LockerMalfunction",
            "Locker",
            "Tủ lỗi / Mất điện / Ngưng hoạt động",
            IncidentHandlingMode.OnSiteRequired,
            true,
            "Sự cố mức Khẩn cấp ảnh hưởng toàn tủ. Hệ thống tự khóa phân bổ đơn mới và đưa tủ lên hàng đợi tới tủ để nhân viên phụ trách tiếp nhận và xuất phát.",
            [
                new(1, "Tiếp nhận & bấm Bắt đầu đến tủ ngay", "Tiếp nhận sự cố, sau đó bấm Bắt đầu đến tủ và chọn thời gian dự kiến để toàn bộ cư dân bị ảnh hưởng theo dõi được."),
                new(2, "Kiểm tra nguồn điện & kết nối IoT", "Kiểm tra nguồn, CB, bộ điều khiển ESP32 và kết nối mạng tại tủ."),
                new(3, "Xử lý hoặc lập phiếu bảo trì", "Khắc phục tại chỗ hoặc tạo phiếu bảo trì nếu cần thay thế linh kiện rồi cập nhật kết quả.")
            ]),
        new(
            "DoorOpenTooLong",
            "DoorOpenTooLong",
            "Cửa ngăn mở quá lâu",
            IncidentHandlingMode.OnSiteRequired,
            true,
            "Cảm biến cửa báo ngăn mở liên tục quá ngưỡng cho phép. Cần kiểm tra đóng cửa an toàn.",
            [
                new(1, "Xác định ngăn đang mở", "Kiểm tra cảm biến cửa ngăn trong chi tiết tủ."),
                new(2, "Tới tủ kiểm tra & đóng cửa", "Nếu người dùng quên đóng hoặc kẹt chốt, di chuyển tới tủ kiểm tra và đóng kín ngăn."),
                new(3, "Tự động đóng hoặc xác nhận xử lý", "Sự cố tự đóng khi cảm biến báo cửa đã đóng, hoặc nhân viên xác nhận thủ công.")
            ]),
        new(
            "RetrievalIssue",
            "Retrieval",
            "Sự cố khi nhận hàng",
            IncidentHandlingMode.RemoteThenOnSite,
            false,
            "Kiểm tra điều kiện nhận hàng (OTP, thanh toán phí quá hạn, kết nối tủ). Chuyển tới tủ nếu lỗi khóa ngăn.",
            [
                new(1, "Kiểm tra điều kiện nhận hàng", "Xác minh trạng thái kiện hàng, phí quá hạn hoặc mã OTP/quyền mở từ xa của cư dân."),
                new(2, "Hỗ trợ mở ngăn từ xa", "Nếu đủ điều kiện nhận hàng mà app không mở được, thử Mở khóa khẩn cấp ngăn."),
                new(3, "Xuất phát tới tủ nếu cần", "Nếu tủ ngoại tuyến hoặc kẹt cửa vật lý, tiếp nhận rồi bấm Bắt đầu đến tủ (hoặc Yêu cầu đến tủ) để hỗ trợ hiện trường.")
            ]),
        new(
            "ParcelIssue",
            "Parcel",
            "Sự cố bưu kiện",
            IncidentHandlingMode.Remote,
            false,
            "CSKH xử lý từ xa: đối chiếu ảnh kiện hàng, lịch sử mở ngăn và liên hệ cư dân/shipper.",
            [
                new(1, "Đối chiếu thông tin kiện hàng", "Kiểm tra mã kiện, ảnh vận đơn khi shipper gửi và lịch sử truy cập ngăn."),
                new(2, "Liên hệ xác minh với cư dân/shipper", "Gọi hoặc nhắn xác nhận nhầm ngăn, thiếu hàng hoặc tình trạng gói hàng."),
                new(3, "Đến tủ kiểm tra nếu cần thiết", "Chỉ bấm Bắt đầu đến tủ hoặc Yêu cầu đến tủ nếu cần mở ngăn kiểm tra trực tiếp hàng hóa.")
            ]),
        new(
            "ReturnIssue",
            "Return",
            "Sự cố gửi trả hàng",
            IncidentHandlingMode.RemoteThenOnSite,
            false,
            "Kiểm tra phiên gửi trả hàng, mã lấy hàng của shipper hoặc hỗ trợ mở ngăn nếu bị kẹt.",
            [
                new(1, "Kiểm tra trạng thái yêu cầu trả hàng", "Xác minh ngăn đã phân bổ và mã lấy hàng còn hiệu lực hay chưa."),
                new(2, "Hỗ trợ thao tác hoặc mở ngăn", "Hướng dẫn lại hoặc mở khóa khẩn cấp nếu ngăn không mở."),
                new(3, "Cập nhật kết quả", "Ghi nhận kết quả hỗ trợ cho cư dân/shipper.")
            ]),
        new(
            "PaymentIssue",
            "Payment",
            "Sự cố thanh toán / Phí quá hạn",
            IncidentHandlingMode.Remote,
            false,
            "CSKH đối soát giao dịch PayOS / phí quá hạn từ xa. Chuyển cấp Admin nếu cần điều chỉnh tài chính.",
            [
                new(1, "Kiểm tra giao dịch thanh toán", "Đối chiếu mã giao dịch PayOS và trạng thái cước phí quá hạn của kiện hàng."),
                new(2, "Hướng dẫn hoặc chuyển cấp Admin", "Nếu đã trừ tiền nhưng chưa cập nhật hoặc cần hoàn/điều chỉnh phí, chuyển cấp lên Quản trị viên.")
            ]),
        new(
            "Other",
            "Other",
            "Vấn đề khác",
            IncidentHandlingMode.Remote,
            false,
            "Tiếp nhận và xác định hướng xử lý từ xa hoặc xếp lịch đến tủ tùy tình huống thực tế.",
            [
                new(1, "Tiếp nhận & đọc mô tả chi tiết", "Xem ảnh bằng chứng và mô tả của người báo cáo."),
                new(2, "Chọn hướng xử lý phù hợp", "Xử lý từ xa qua điện thoại/hệ thống hoặc bấm Bắt đầu đến tủ (hoặc Yêu cầu đến tủ) nếu cần kiểm tra trực tiếp.")
            ])
    ];

    public static CategoryDefinition Resolve(string type, string? requestedCategory, LockerConnectionStatus? lockerConnection = null)
    {
        CategoryDefinition? matched = null;
        if (!string.IsNullOrWhiteSpace(requestedCategory))
        {
            string trimmed = requestedCategory.Trim();
            matched = Definitions.FirstOrDefault(item =>
                item.Category.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        }

        matched ??= InferFromType(type);

        bool requiresSiteVisit = matched.DefaultRequiresSiteVisit ||
            (matched.HandlingMode == IncidentHandlingMode.RemoteThenOnSite &&
             lockerConnection == LockerConnectionStatus.Offline);

        return matched with { DefaultRequiresSiteVisit = requiresSiteVisit };
    }

    public static CategoryDefinition InferFromType(string type) => type.Trim().ToLowerInvariant() switch
    {
        "locker" => Definitions[1],
        "compartment" => Definitions[0],
        "dooropentoolong" => Definitions[2],
        "retrieval" => Definitions[3],
        "parcel" => Definitions[4],
        "return" => Definitions[5],
        "payment" => Definitions[6],
        _ => Definitions[7]
    };

    public static IncidentPlaybookDto ToPlaybookDto(string type, string? category)
    {
        CategoryDefinition def = Resolve(type, category);
        return new IncidentPlaybookDto(def.Category, def.Label, def.HandlingMode, def.Summary, def.Steps);
    }
}
