using EcommerceSecondHand.Models;
using EcommerceSecondHand.Repositories.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace EcommerceSecondHand.Areas.Admin.Controllers
{
    [Area("Admin")]
    [Authorize(Roles = "Admin")]
    public class OrdersController : Controller
    {
        private readonly IOrderRepository _orderRepository;
        private readonly IProductRepository _productRepository;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IPaymentTransactionRepository _transactionRepository;

        private const string ErrorKey = "ErrorMessage";
        private const string SuccessKey = "SuccessMessage";

        public OrdersController(
            IOrderRepository orderRepository,
            IProductRepository productRepository,
            UserManager<ApplicationUser> userManager,
            IPaymentTransactionRepository transactionRepository)
        {
            _orderRepository = orderRepository;
            _productRepository = productRepository;
            _userManager = userManager;
            _transactionRepository = transactionRepository;
        }

        // GET: Admin/Orders
        [HttpGet]
        public async Task<IActionResult> Index(string? search, OrderStatus? status, int page = 1, int pageSize = 20)
        {
            var orders = await _orderRepository.GetFilteredOrdersAsync(search, status, page, pageSize);
            var totalCount = await _orderRepository.CountFilteredOrdersAsync(search, status);

            ViewBag.Search = search;
            ViewBag.Status = status;
            ViewBag.Page = page;
            ViewBag.PageSize = pageSize;
            ViewBag.TotalPages = (int)Math.Ceiling(totalCount / (double)pageSize);
            return View(orders);
        }

        // GET: Admin/Orders/Details/5
        [HttpGet]
        public async Task<IActionResult> Details(int id)
        {
            var order = await _orderRepository.GetOrderWithDetailsAsync(id); // Include OrderItems + Product
            if (order == null) return NotFound();
            return View(order);
        }

        // POST: Admin/Orders/UpdateStatus
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateStatus(int id, OrderStatus status)
        {
            var order = await _orderRepository.GetOrderWithDetailsAsync(id);
            if (order == null)
            {
                TempData[ErrorKey] = "Không tìm thấy đơn hàng.";
                return RedirectToAction(nameof(Index));
            }

            // Không chấp nhận trạng thái Accepted (đã loại bỏ)
            if (status == OrderStatus.Accepted)
            {
                TempData[ErrorKey] = "Trạng thái 'Đã chấp nhận' đã bị loại bỏ.";
                return RedirectToAction(nameof(Details), new { id });
            }

            // Rule chuyển trạng thái — KHÔNG cho Completed -> Refunded
            bool IsValidTransition(OrderStatus from, OrderStatus to) => (from, to) switch
            {
                (OrderStatus.Pending, OrderStatus.Completed) => true,
                (OrderStatus.Pending, OrderStatus.Canceled) => true,
                // (OrderStatus.Completed, OrderStatus.Refunded) => false // chặn
                _ => false
            };
            if (!IsValidTransition(order.Status, status))
            {
                TempData[ErrorKey] = $"Không thể chuyển {order.Status} → {status}.";
                return RedirectToAction(nameof(Details), new { id });
            }

            // ====== Trừ kho khi Pending -> Completed (idempotent) ======
            if (order.Status == OrderStatus.Pending && status == OrderStatus.Completed)
            {
                // 1) Kiểm tra tồn kho
                foreach (var it in order.OrderItems ?? Enumerable.Empty<OrderItem>())
                {
                    var p = it.Product ?? await _productRepository.GetByIdAsync(it.ProductId);
                    if (p == null || p.Quantity < it.Quantity)
                    {
                        TempData[ErrorKey] = $"Sản phẩm {(p?.Name ?? it.ProductId.ToString())} không đủ hàng.";
                        return RedirectToAction(nameof(Details), new { id });
                    }
                }

                // 2) Trừ kho
                foreach (var it in order.OrderItems!)
                {
                    var p = it.Product ?? await _productRepository.GetByIdAsync(it.ProductId);
                    p.Quantity -= it.Quantity;
                    if (p.Quantity < 0) p.Quantity = 0;
                    var inStock = p.Quantity > 0;
                    p.IsAvailable = inStock;
                    p.IsActive = inStock;
                    p.UpdatedAt = DateTime.UtcNow;
                    await _productRepository.UpdateAsync(p);
                }
                await _productRepository.SaveAsync();
            }
            // ===========================================================

            order.Status = status;
            order.UpdatedAt = DateTime.UtcNow;

            try
            {
                // Chia tiền khi hoàn tất (ví), KHÔNG cộng hoa hồng vào số dư hệ thống
                bool needPayout = status == OrderStatus.Completed
                                  && order.PaymentStatus == PaymentStatus.Paid
                                  && string.Equals(order.PaymentMethod, "Wallet", StringComparison.OrdinalIgnoreCase);

                if (needPayout)
                {
                    var admins = await _userManager.GetUsersInRoleAsync("Admin");
                    var admin = admins.FirstOrDefault();
                    if (admin == null)
                    {
                        TempData[ErrorKey] = "Không có ví hệ thống (Admin).";
                        return RedirectToAction(nameof(Details), new { id });
                    }

                    var orderNo = string.IsNullOrWhiteSpace(order.OrderNumber) ? order.Id.ToString() : order.OrderNumber;
                    var payoutRef = $"PAYOUT-ORD-{orderNo}";
                    var commissionRef = $"COM-ORD-{orderNo}";

                    var existingPayout = await _transactionRepository.GetTransactionByReferenceAsync(payoutRef);
                    var existingCommission = await _transactionRepository.GetTransactionByReferenceAsync(commissionRef);

                    var commission = Math.Round(order.TotalAmount * 0.10m, 2);
                    var vendorAmount = order.TotalAmount - commission;

                    // 1) Trả 90% cho vendor từ ví hệ thống
                    if (existingPayout == null && !string.IsNullOrEmpty(order.VendorId))
                    {
                        var vendor = await _userManager.FindByIdAsync(order.VendorId);
                        if (vendor != null)
                        {
                            if (admin.WalletBalance < vendorAmount)
                            {
                                TempData[ErrorKey] = "Ví hệ thống không đủ để chi trả cho người bán.";
                                return RedirectToAction(nameof(Details), new { id });
                            }

                            admin.WalletBalance -= vendorAmount;
                            vendor.WalletBalance += vendorAmount;
                            await _userManager.UpdateAsync(admin);
                            await _userManager.UpdateAsync(vendor);

                            await _transactionRepository.AddAsync(new PaymentTransaction
                            {
                                UserId = vendor.Id,
                                Amount = vendorAmount,
                                Type = TransactionType.Sale,
                                Status = TransactionStatus.Completed,
                                TransactionReference = payoutRef,
                                Description = $"Nhận tiền bán đơn #{orderNo} (90%)",
                                CreatedAt = DateTime.UtcNow,
                                CompletedAt = DateTime.UtcNow,
                                OrderId = order.Id,
                                PaymentMethod = "Wallet"
                            });
                        }
                    }

                    // 2) Ghi nhận hoa hồng 10% (chỉ ghi transaction, KHÔNG cộng vào số dư hệ thống)
                    if (existingCommission == null)
                    {
                        await _transactionRepository.AddAsync(new PaymentTransaction
                        {
                            UserId = admin.Id,
                            Amount = commission,
                            Type = TransactionType.AdminAdjustment,
                            Status = TransactionStatus.Completed,
                            TransactionReference = commissionRef,
                            Description = $"Hoa hồng 10% đơn #{orderNo}",
                            CreatedAt = DateTime.UtcNow,
                            CompletedAt = DateTime.UtcNow,
                            OrderId = order.Id,
                            PaymentMethod = "Wallet"
                        });
                    }

                    await _transactionRepository.SaveAsync();
                }

                await _orderRepository.UpdateAsync(order);
                await _orderRepository.SaveAsync();
            }
            catch
            {
                TempData[ErrorKey] = "Không thể cập nhật trạng thái đơn hàng.";
                return RedirectToAction(nameof(Details), new { id });
            }

            TempData[SuccessKey] = "Đã cập nhật trạng thái đơn hàng.";
            return RedirectToAction(nameof(Details), new { id });
        }

        // POST: Admin/Orders/CancelOrder/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CancelOrder(int id)
        {
            var order = await _orderRepository.GetByIdAsync(id);
            if (order == null)
            {
                TempData[ErrorKey] = "Không tìm thấy đơn hàng.";
                return RedirectToAction(nameof(Index));
            }

            var admin = await _userManager.GetUserAsync(User);
            if (admin == null)
            {
                TempData[ErrorKey] = "Phiên đăng nhập không hợp lệ.";
                return RedirectToAction(nameof(Details), new { id });
            }

            order.Status = OrderStatus.Canceled;
            order.CanceledByUserId = admin.Id;
            order.CanceledAt = DateTime.UtcNow;
            order.UpdatedAt = DateTime.UtcNow;

            await _orderRepository.UpdateAsync(order);
            await _orderRepository.SaveAsync();

            TempData[SuccessKey] = "✅ Đơn đã bị Admin hủy.";
            return RedirectToAction(nameof(Details), new { id });
        }
    }
}
