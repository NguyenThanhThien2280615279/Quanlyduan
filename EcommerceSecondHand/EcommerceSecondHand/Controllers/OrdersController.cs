using EcommerceSecondHand.Models;
using EcommerceSecondHand.Repositories.Interfaces;
using EcommerceSecondHand.Filters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace EcommerceSecondHand.Controllers
{
    [Authorize]
    [DisallowRole("Admin")]
    public class OrdersController : Controller
    {
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IOrderRepository _orderRepository;
        private readonly IProductRepository _productRepository;
        private readonly INotificationRepository _notificationRepository;
        private readonly IPaymentTransactionRepository _transactionRepository;

        public OrdersController(
            UserManager<ApplicationUser> _userManager,
            IOrderRepository orderRepository,
            INotificationRepository notificationRepository,
            IPaymentTransactionRepository transactionRepository,
            IProductRepository productRepository)
        {
            this._userManager = _userManager;
            _orderRepository = orderRepository;
            _notificationRepository = notificationRepository;
            _transactionRepository = transactionRepository;
            _productRepository = productRepository;
        }

        public async Task<IActionResult> Index()
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null)
            {
                return NotFound();
            }

            var orders = await _orderRepository.GetUserOrdersAsync(user.Id);
            return View(orders);
        }

        public async Task<IActionResult> Details(int id)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null)
            {
                return NotFound();
            }

            var order = await _orderRepository.GetOrderWithDetailsAsync(id);
            if (order == null || order.UserId != user.Id)
            {
                return NotFound();
            }

            return View(order);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Cancel(int id)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null)
            {
                return NotFound();
            }

            var order = await _orderRepository.GetOrderWithItemsAsync(id);
            if (order == null || order.UserId != user.Id)
            {
                return NotFound();
            }

            // Kiểm tra xem đơn hàng có thể hủy không
            if (order.Status != OrderStatus.Pending && order.Status != OrderStatus.Accepted)
            {
                TempData["ErrorMessage"] = "Đơn hàng này không thể hủy.";
                return RedirectToAction(nameof(Details), new { id = id });
            }

            // Hủy đơn hàng
            order.Status = OrderStatus.Canceled;
            order.UpdatedAt = DateTime.UtcNow;

            // Nếu đã thanh toán bằng ví thì hoàn tiền và giải phóng escrow admin
            if (order.PaymentStatus == PaymentStatus.Paid && string.Equals(order.PaymentMethod, "Wallet", StringComparison.OrdinalIgnoreCase))
            {
                var buyer = await _userManager.FindByIdAsync(order.UserId);
                if (buyer != null)
                {
                    buyer.WalletBalance += order.TotalAmount;
                    await _userManager.UpdateAsync(buyer);
                }

                // Ghi giao dịch hoàn tiền
                var refundTx = new PaymentTransaction
                {
                    UserId = order.UserId,
                    Amount = order.TotalAmount,
                    Type = TransactionType.Refund,
                    Status = TransactionStatus.Completed,
                    TransactionReference = $"CXL-ORD-{order.OrderNumber}",
                    Description = $"Hoàn tiền hủy đơn #{order.OrderNumber}",
                    CreatedAt = DateTime.UtcNow,
                    CompletedAt = DateTime.UtcNow,
                    OrderId = order.Id
                };
                await _transactionRepository.AddAsync(refundTx);

                // Giảm ví admin do giải phóng tiền tạm giữ
                var admins = await _userManager.GetUsersInRoleAsync("Admin");
                var admin = admins.FirstOrDefault();
                if (admin != null)
                {
                    if (admin.WalletBalance >= order.TotalAmount)
                    {
                        admin.WalletBalance -= order.TotalAmount;
                        await _userManager.UpdateAsync(admin);

                        var adminReleaseTx = new PaymentTransaction
                        {
                            UserId = admin.Id,
                            Amount = order.TotalAmount,
                            Type = TransactionType.Withdraw,
                            Status = TransactionStatus.Completed,
                            TransactionReference = $"ESCROW-RELEASE-ORD-{order.OrderNumber}",
                            Description = $"Giải phóng escrow khi hủy đơn #{order.OrderNumber}",
                            CreatedAt = DateTime.UtcNow,
                            CompletedAt = DateTime.UtcNow,
                            OrderId = order.Id
                        };
                        await _transactionRepository.AddAsync(adminReleaseTx);
                    }
                }

                await _transactionRepository.SaveAsync();

                order.PaymentStatus = PaymentStatus.Refunded;
            }

            await _orderRepository.UpdateAsync(order);
            await _orderRepository.SaveAsync();

            // Khôi phục lại tình trạng sản phẩm
            if (order.OrderItems != null)
            {
                foreach (var item in order.OrderItems)
                {
                    var product = item.Product ?? await _productRepository.GetByIdAsync(item.ProductId);
                    if (product != null)
                    {
                        // Tăng lại số lượng theo số lượng trong đơn
                        product.Quantity = Math.Max(0, product.Quantity) + Math.Max(1, item.Quantity);
                        product.IsAvailable = true;
                        product.IsActive = true;
                        product.UpdatedAt = DateTime.UtcNow;
                        await _productRepository.UpdateAsync(product);
                    }
                }
                await _productRepository.SaveAsync();
            }

            // Tạo thông báo cho người dùng
            var notification = new Notification
            {
                UserId = user.Id,
                Title = "Đơn hàng đã bị hủy",
                Message = $"Đơn hàng #{order.OrderNumber} đã bị hủy thành công.",
                Type = NotificationType.Order,
                IsRead = false,
                CreatedAt = DateTime.UtcNow,
                RelatedEntityId = order.Id.ToString(),
                ActionUrl = $"/Orders/Details/{order.Id}"
            };

            await _notificationRepository.AddAsync(notification);
            await _notificationRepository.SaveAsync();

            // Tạo thông báo cho người bán
            if (!string.IsNullOrEmpty(order.VendorId))
            {
                var vendorNotification = new Notification
                {
                    UserId = order.VendorId,
                Title = "Đơn hàng đã bị hủy",
                    Message = $"Đơn hàng #{order.OrderNumber} đã bị khách hàng hủy.",
                    Type = NotificationType.Order,
                    IsRead = false,
                    CreatedAt = DateTime.UtcNow,
                    RelatedEntityId = order.Id.ToString(),
                    ActionUrl = $"/Vendor/Orders/Details/{order.Id}"
                };

                await _notificationRepository.AddAsync(vendorNotification);
                await _notificationRepository.SaveAsync();
            }

            TempData["SuccessMessage"] = "Đơn hàng đã được hủy thành công.";
            return RedirectToAction(nameof(Details), new { id = id });
        }

        
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RequestReturn(int id)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null)
            {
                return NotFound();
            }

            var order = await _orderRepository.GetByIdAsync(id);
            if (order == null || order.UserId != user.Id)
            {
                return NotFound();
            }

            if (order.Status != OrderStatus.Accepted)
            {
                TempData["ErrorMessage"] = "Chỉ có thể trả hàng khi đơn ở trạng thái Accepted.";
                return RedirectToAction(nameof(Details), new { id });
            }

            order.Status = OrderStatus.Refunded;
            order.UpdatedAt = DateTime.UtcNow;

            if (order.PaymentStatus == PaymentStatus.Paid)
            {
                // Hoàn ví cho khách
                var buyer = await _userManager.FindByIdAsync(order.UserId);
                if (buyer != null)
                {
                    buyer.WalletBalance += order.TotalAmount;
                    await _userManager.UpdateAsync(buyer);
                }

                // Ghi giao dịch hoàn tiền
                var refundTx = new PaymentTransaction
                {
                    UserId = order.UserId,
                    Amount = order.TotalAmount,
                    Type = TransactionType.Refund,
                    Status = TransactionStatus.Completed,
                    TransactionReference = $"RET-ORD-{order.OrderNumber}",
                    Description = $"Khách trả hàng đơn #{order.OrderNumber}",
                    CreatedAt = DateTime.UtcNow,
                    CompletedAt = DateTime.UtcNow,
                    OrderId = order.Id
                };
                await _transactionRepository.AddAsync(refundTx);

                // Giải phóng escrow từ admin
                var admins = await _userManager.GetUsersInRoleAsync("Admin");
                var admin = admins.FirstOrDefault();
                if (admin != null)
                {
                    if (admin.WalletBalance >= order.TotalAmount)
                    {
                        admin.WalletBalance -= order.TotalAmount;
                        await _userManager.UpdateAsync(admin);

                        var adminReleaseTx = new PaymentTransaction
                        {
                            UserId = admin.Id,
                            Amount = order.TotalAmount,
                            Type = TransactionType.Withdraw,
                            Status = TransactionStatus.Completed,
                            TransactionReference = $"ESCROW-RELEASE-ORD-{order.OrderNumber}",
                            Description = $"Giải phóng escrow khi trả hàng #{order.OrderNumber}",
                            CreatedAt = DateTime.UtcNow,
                            CompletedAt = DateTime.UtcNow,
                            OrderId = order.Id
                        };
                        await _transactionRepository.AddAsync(adminReleaseTx);
                    }
                }

                await _transactionRepository.SaveAsync();
            }

            await _orderRepository.UpdateAsync(order);
            await _orderRepository.SaveAsync();

            // Thông báo cho khách
            var notification = new Notification
            {
                UserId = user.Id,
                Title = "Yêu cầu trả hàng đã xử lý",
                Message = $"Đơn hàng #{order.OrderNumber} đã được hoàn tiền.",
                Type = NotificationType.Order,
                IsRead = false,
                CreatedAt = DateTime.UtcNow,
                RelatedEntityId = order.Id.ToString(),
                ActionUrl = $"/Orders/Details/{order.Id}"
            };
            await _notificationRepository.AddAsync(notification);
            await _notificationRepository.SaveAsync();

            // Thông báo cho người bán
            if (!string.IsNullOrEmpty(order.VendorId))
            {
                var vendorNotification = new Notification
                {
                    UserId = order.VendorId,
                    Title = "Đơn hàng bị trả",
                    Message = $"Khách đã trả đơn #{order.OrderNumber}.",
                    Type = NotificationType.Order,
                    IsRead = false,
                    CreatedAt = DateTime.UtcNow,
                    RelatedEntityId = order.Id.ToString(),
                    ActionUrl = $"/Vendor/Orders/Details/{order.Id}"
                };

                await _notificationRepository.AddAsync(vendorNotification);
                await _notificationRepository.SaveAsync();
            }

            TempData["SuccessMessage"] = "Đã hoàn tiền đơn hàng.";
            return RedirectToAction(nameof(Details), new { id });
        }
    }
}