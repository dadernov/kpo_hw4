#!/usr/bin/env bash
# Сквозная проверка ВышМаркета после `docker compose up -d --build`.
# Нужны: bash, curl, jq.
#
# Что проверяется:
#   1. Успешная оплата: NEW -> FINISHED, баланс уменьшился.
#   2. Недостаточно средств: NEW -> CANCELLED (INSUFFICIENT_FUNDS), баланс не изменился.
#   3. Нет счёта: NEW -> CANCELLED (ACCOUNT_NOT_FOUND).
#   4. Дубликаты сообщений (тот же message_id и другие message_id для того же заказа),
#      вброшенные прямо в RabbitMQ: деньги списаны ровно один раз.
#   5. 50 параллельных пополнений: ни одно не потерялось (CAS).
#   6. 20 параллельных заказов по 10 при балансе 100: ровно 10 оплачено, баланс 0, не ушёл в минус.
#   7. Idempotency-Key на пополнении: повтор не пополняет второй раз.
set -euo pipefail

BASE="${BASE:-http://localhost:8080}"
RABBIT="${RABBIT:-http://localhost:15672}"
RABBIT_AUTH="${RABBIT_AUTH:-vyshmarket:vyshmarket}"

pass=0; fail=0
ok()   { echo "  ✅ $*"; pass=$((pass+1)); }
bad()  { echo "  ❌ $*"; fail=$((fail+1)); }
check() { if [[ "$2" == "$3" ]]; then ok "$1 ($2)"; else bad "$1: expected '$3', got '$2'"; fi; }
uuid() { cat /proc/sys/kernel/random/uuid 2>/dev/null || uuidgen | tr 'A-Z' 'a-z'; }

api() { # api METHOD PATH USER [JSON] [extra curl args...]
  local method=$1 path=$2 user=$3 body=${4:-}; shift 4 || shift $#
  if [[ -n "$body" ]]; then
    curl -sS -X "$method" "$BASE$path" -H "X-User-Id: $user" -H "Content-Type: application/json" -d "$body" "$@"
  else
    curl -sS -X "$method" "$BASE$path" -H "X-User-Id: $user" "$@"
  fi
}

balance() { api GET /accounts/balance "$1" | jq '.balance + 0'; }

wait_status() { # wait_status USER ORDER_ID -> финальный статус
  local s
  for _ in $(seq 1 60); do
    s=$(api GET "/orders/$2/status" "$1" | jq -r '.status')
    [[ "$s" != "NEW" ]] && { echo "$s"; return; }
    sleep 0.5
  done
  echo "$s"
}

publish_raw() { # publish_raw MESSAGE_ID ORDER_ID USER_ID AMOUNT — вброс сообщения в обход Orders Service
  local payload; payload=$(jq -cn --arg o "$2" --arg u "$3" --argjson a "$4" '{order_id:$o,user_id:$u,amount:$a}')
  curl -sS -u "$RABBIT_AUTH" -H "Content-Type: application/json" \
    -X POST "$RABBIT/api/exchanges/%2F/vyshmarket.events/publish" \
    -d "$(jq -cn --arg id "$1" --arg p "$payload" \
      '{properties:{message_id:$id,delivery_mode:2,type:"payment.requested.v1",content_type:"application/json"},
        routing_key:"payment.requested",payload:$p,payload_encoding:"string"}')" | jq -r '.routed'
}

echo "== 0. Ждём готовности gateway и сервисов"
for _ in $(seq 1 90); do
  if curl -fsS "$BASE/orders" -H "X-User-Id: $(uuid)" >/dev/null 2>&1 \
     && curl -sS -o /dev/null -w '%{http_code}' "$BASE/accounts/balance" -H "X-User-Id: $(uuid)" | grep -q 404; then
    break
  fi
  sleep 2
done

echo "== 1. Счёт, пополнение, успешный заказ"
U1=$(uuid)
check "создание счёта -> 201" "$(api POST /accounts "$U1" "" -o /dev/null -w '%{http_code}')" "201"
check "повторное создание -> 409" "$(api POST /accounts "$U1" "" -o /dev/null -w '%{http_code}')" "409"
check "пополнение на 1000" "$(api POST /accounts/top-up "$U1" '{"amount":1000}' | jq '.balance + 0')" "1000"
O1=$(api POST /orders "$U1" '{"amount":300,"description":"Термос «Горячий фикс»"}' | jq -r '.id')
check "заказ на 300 оплачен" "$(wait_status "$U1" "$O1")" "FINISHED"
check "баланс после оплаты" "$(balance "$U1")" "700"

echo "== 2. Недостаточно средств"
O2=$(api POST /orders "$U1" '{"amount":5000,"description":"Слишком дорого"}' | jq -r '.id')
check "заказ на 5000 отменён" "$(wait_status "$U1" "$O2")" "CANCELLED"
check "причина" "$(api GET "/orders/$O2" "$U1" | jq -r '.failure_reason')" "INSUFFICIENT_FUNDS"
check "баланс не изменился" "$(balance "$U1")" "700"

echo "== 3. Нет счёта"
U2=$(uuid)
O3=$(api POST /orders "$U2" '{"amount":10,"description":"Без счёта"}' | jq -r '.id')
check "заказ без счёта отменён" "$(wait_status "$U2" "$O3")" "CANCELLED"
check "причина" "$(api GET "/orders/$O3" "$U2" | jq -r '.failure_reason')" "ACCOUNT_NOT_FOUND"

echo "== 4. Дубликаты сообщений (вброс в RabbitMQ)"
DUP_ORDER=$(uuid); DUP_MSG=$(uuid)
for _ in 1 2 3; do publish_raw "$DUP_MSG" "$DUP_ORDER" "$U1" 100 >/dev/null; done   # тот же message_id ×3
for _ in 1 2; do publish_raw "$(uuid)" "$DUP_ORDER" "$U1" 100 >/dev/null; done      # другие message_id, тот же заказ ×2
publish_raw "$(uuid)" "$O1" "$U1" 300 >/dev/null                                     # повтор оплаты уже оплаченного O1
sleep 4
check "5 доставок про один заказ -> одно списание" \
  "$(api GET /accounts/operations "$U1" | jq --arg o "$DUP_ORDER" '[.[]|select(.order_id==$o)]|length')" "1"
check "повтор для O1 не списал второй раз" \
  "$(api GET /accounts/operations "$U1" | jq --arg o "$O1" '[.[]|select(.order_id==$o)]|length')" "1"
check "баланс = 700 - 100" "$(balance "$U1")" "600"
check "статус O1 не изменился" "$(api GET "/orders/$O1/status" "$U1" | jq -r '.status')" "FINISHED"

echo "== 5. 50 параллельных пополнений по 1.00"
for _ in $(seq 1 50); do api POST /accounts/top-up "$U1" '{"amount":1.00}' -o /dev/null & done; wait
check "ни одно пополнение не потерялось" "$(balance "$U1")" "650"

echo "== 6. 20 параллельных заказов по 10 при балансе 100"
U3=$(uuid)
api POST /accounts "$U3" "" -o /dev/null
api POST /accounts/top-up "$U3" '{"amount":100}' -o /dev/null
for i in $(seq 1 20); do api POST /orders "$U3" "{\"amount\":10,\"description\":\"Кружка #$i\"}" -o /dev/null & done; wait
for _ in $(seq 1 40); do
  [[ "$(api GET /orders "$U3" | jq '[.[]|select(.status=="NEW")]|length')" == "0" ]] && break; sleep 0.5
done
check "оплачено ровно 10 заказов" "$(api GET /orders "$U3" | jq '[.[]|select(.status=="FINISHED")]|length')" "10"
check "отменено 10 заказов" "$(api GET /orders "$U3" | jq '[.[]|select(.status=="CANCELLED")]|length')" "10"
check "баланс ровно 0" "$(balance "$U3")" "0"

echo "== 7. Idempotency-Key на пополнении"
KEY=$(uuid)
api POST /accounts/top-up "$U3" '{"amount":25}' -H "Idempotency-Key: $KEY" -o /dev/null
api POST /accounts/top-up "$U3" '{"amount":25}' -H "Idempotency-Key: $KEY" -o /dev/null
check "повтор с тем же ключом не пополнил второй раз" "$(balance "$U3")" "25"
check "тот же ключ с другой суммой -> 422" \
  "$(api POST /accounts/top-up "$U3" '{"amount":30}' -H "Idempotency-Key: $KEY" -o /dev/null -w '%{http_code}')" "422"

echo "== 8. Валидация и изоляция пользователей"
check "без X-User-Id -> 400" "$(curl -sS -o /dev/null -w '%{http_code}' "$BASE/orders")" "400"
check "сумма 0 -> 400" "$(api POST /orders "$U1" '{"amount":0,"description":"x"}' -o /dev/null -w '%{http_code}')" "400"
check "чужой заказ -> 404" "$(api GET "/orders/$O1" "$U3" -o /dev/null -w '%{http_code}')" "404"

echo
echo "Итог: $pass passed, $fail failed"
[[ $fail -eq 0 ]]
