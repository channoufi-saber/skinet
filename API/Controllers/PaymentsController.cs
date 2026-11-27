
using API.Extensions;
using API.SignalR;
using Core.Entities;
using Core.Entities.OrderAggregate;
using Core.Interfaces;
using Core.Specifications;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Stripe;

namespace API.Controllers
{
    public class PaymentsController(
        IPaymentService paymentService,
        IUnitOfWork unit, IHubContext<NotificationHub> hubContext,
        ILogger<PaymentsController> logger,
        IConfiguration config) : BaseApiController
    {
        private readonly string _whSecret =
            config["StripeSettings:WhSecret"] ?? string.Empty;

        [Authorize]
        [HttpPost("{cartId}")]
        public async Task<ActionResult<ShoppingCart>> CreateOrUpdatePaymentIntent(string cartId)
        {
            var cart = await paymentService.CreateOrUpdatePaymentIntent(cartId);

            if (cart == null)
                return BadRequest("Problem with your cart");

            return Ok(cart);
        }

        [HttpGet("delivery-methods")]
        public async Task<ActionResult<IReadOnlyList<DeliveryMethod>>> GetDeliveryMethods()
        {
            return Ok(await unit.Repository<DeliveryMethod>().ListAllAsync());
        }

        [HttpPost("webhook")]
        public async Task<IActionResult> StripeWebhook()
        {
            var json = await new StreamReader(Request.Body).ReadToEndAsync();

            Event stripeEvent;

            // 1. Vérifier la signature et construire l'événement Stripe
            try
            {
                logger.LogInformation("WEBHOOK: Stripe request received");

                logger.LogInformation(
                    "WEBHOOK: Signature header exists = {Exists}",
                    Request.Headers.ContainsKey("Stripe-Signature")
                );

                logger.LogInformation(
                    "WEBHOOK: Webhook secret configured = {Configured}",
                    !string.IsNullOrEmpty(_whSecret)
                );

                stripeEvent = ConstructStripeEvent(json);

                logger.LogInformation(
                    "WEBHOOK: Event constructed successfully. Type = {EventType}",
                    stripeEvent.Type
                );
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "WEBHOOK: Event construction or signature validation failed"
                );

                return BadRequest("Invalid Stripe event or signature");
            }

            // 2. Traiter uniquement payment_intent.succeeded
            if (stripeEvent.Type != "payment_intent.succeeded")
            {
                logger.LogInformation(
                    "WEBHOOK: Ignoring event type {EventType}",
                    stripeEvent.Type
                );

                return Ok();
            }

            // 3. Vérifier que l'objet reçu est bien un PaymentIntent
            if (stripeEvent.Data.Object is not PaymentIntent intent)
            {
                logger.LogError(
                    "WEBHOOK: Invalid event object. Actual type = {ObjectType}",
                    stripeEvent.Data.Object?.GetType().FullName
                );

                return BadRequest("Invalid PaymentIntent event data");
            }

            // 4. Traiter le paiement et mettre à jour la commande
            try
            {
                await HandlePaymentIntentSucceeded(intent);

                logger.LogInformation(
                    "WEBHOOK: PaymentIntent {PaymentIntentId} processed successfully",
                    intent.Id
                );

                return Ok();
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "WEBHOOK: Failed to process PaymentIntent {PaymentIntentId}",
                    intent.Id
                );

                return StatusCode(500, "Webhook processing failed");
            }
        }

       

        private Event ConstructStripeEvent(string json)
        {
            return EventUtility.ConstructEvent(
                json,
                Request.Headers["Stripe-Signature"],
                _whSecret,
                throwOnApiVersionMismatch: false
            );
        }

        private async Task HandlePaymentIntentSucceeded(PaymentIntent intent)
        {
            if (intent.Status != "succeeded")
            {
                logger.LogWarning(
                    "WEBHOOK: PaymentIntent {PaymentIntentId} has status {Status}",
                    intent.Id,
                    intent.Status
                );

                return;
            }

            // 1. Rechercher la commande associée au PaymentIntent
            var spec = new OrderSpecification(intent.Id, true);

            var order = await unit.Repository<Order>().GetEntityWithSpec(spec);

            if (order == null)
            {
                logger.LogError(
                    "WEBHOOK: Order not found for PaymentIntent {PaymentIntentId}",
                    intent.Id
                );

                throw new Exception("Order not found");
            }

            // 2. Comparer le montant de la commande avec celui de Stripe
            var orderTotalInCents = (long)Math.Round(
                order.GetTotal() * 100,
                MidpointRounding.AwayFromZero
            );

            logger.LogInformation(
                "WEBHOOK: Comparing amounts. Order = {OrderAmount}, Stripe = {StripeAmount}",
                orderTotalInCents,
                intent.Amount
            );

            // 3. Mettre à jour le statut de la commande
            if (orderTotalInCents != intent.Amount)
            {
                order.Status = OrderStatus.PaymentMismatch;

                logger.LogWarning(
                    "WEBHOOK: Payment amount mismatch for order {OrderId}",
                    order.Id
                );
            }
            else
            {
                order.Status = OrderStatus.PaymentReceived;
            }

            // 4. Enregistrer les modifications en base de données
            var result = await unit.Complete();
            var connectionId = NotificationHub.GetConnectionIdByEmail(order.BuyerEmail);

            if (!string.IsNullOrEmpty(connectionId))
            {
                await hubContext.Clients.Client(connectionId).SendAsync("OrderCompleteNotification",
                    order.ToDto());
            }

            if (!result)
            {
                throw new Exception("Failed to save order status");
            }
        }
    }
}
