// Stripe Elements card form. The card fields are iframes from Stripe, and this page only receives
// the PaymentMethod id after Stripe validates the card. The form still posts to the same Payment
// action with the same PaymentMethodToken field, so the server gateway and workflow are unchanged.
(function () {
    'use strict';

    var form = document.getElementById('payment-form');

    if (!form) {
        return;
    }

    var key = form.getAttribute('data-publishable-key');
    var submit = document.getElementById('payment-submit');
    var errorBox = document.getElementById('card-error');
    var tokenInput = form.querySelector('input[name="PaymentMethodToken"]');

    function showError(message, retryable) {
        if (errorBox) {
            errorBox.textContent = message;
            errorBox.hidden = false;
        }

        if (submit) {
            submit.disabled = !retryable;
        }
    }

    if (!key || !window.Stripe || !tokenInput) {
        showError('The card form could not load. Reload the page or contact support.', false);
        return;
    }

    var stripe = window.Stripe(key);
    var elements = stripe.elements();
    var card = elements.create('card');
    card.mount('#card-element');

    form.addEventListener('submit', function (event) {
        event.preventDefault();

        if (errorBox) {
            errorBox.hidden = true;
            errorBox.textContent = '';
        }

        if (submit) {
            submit.disabled = true;
        }

        stripe.createPaymentMethod({ type: 'card', card: card }).then(function (result) {
            if (result.error) {
                showError(result.error.message || 'The card could not be checked. Try again.', true);
                return;
            }

            tokenInput.value = result.paymentMethod.id;
            form.submit();
        }).catch(function () {
            showError('The card could not be checked. Try again.', true);
        });
    });
})();
