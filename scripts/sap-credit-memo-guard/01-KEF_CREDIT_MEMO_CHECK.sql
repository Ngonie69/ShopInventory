-- =====================================================================================================
-- KEF_CREDIT_MEMO_CHECK: refuses an A/R credit memo (or a credit memo draft) that ZIMRA would refuse.
--
-- Run this in the COMPANY schema (e.g. SET SCHEMA "KEFALOS_USD_NEW2";) as a user that may create
-- procedures there. It only reads. It does nothing until SBO_SP_TransactionNotification calls it
-- (02-TransactionNotification-call.sql).
--
-- Why: a credit note is filed with ZIMRA against ONE invoice, and FDMS refuses it (RCPT035) when the
-- credit notes against that invoice add up to more than the invoice. SAP itself stops a COPIED line
-- going past the invoice's open quantity, but a line typed in by hand (crates, usually) is not linked
-- to anything, and a credit memo with no copied line at all is linked only by the number typed into
-- Customer Ref. No. So SAP lets the credit note exceed the invoice. Two credit notes refused on
-- 9 Nov 2026 (311.85 against 265.65, and 115.50 against 46.20 left) were both built that way.
--
-- WHICH INVOICE - the same rule the fiscal platform uses (Fiscalisation SapCreditNoteLinkResolver, since
-- 2026-11-20) and ShopInventory (SapCreditNoteOriginalInvoice):
--   * Customer Ref. No. (NumAtCard) first: when it is the DocNum of exactly one A/R invoice of the same
--     customer that is not cancelled, that invoice, whatever the lines were copied from.
--   * otherwise, lines copied from exactly one A/R invoice: that invoice.
--   * otherwise refused (70001 or 70004 below).
--
-- Refuses, for a credit memo being added (object 14, 'A') or a credit memo draft being added or
-- changed (object 112 with ObjType 14, 'A' or 'U' - this is what stops the wash bay at "send for
-- approval"):
--   70001  Customer Ref. No. names no invoice of the customer, and lines are copied from more than one
--   70002  a currency different from the invoice's
--   70003  a total above what is left on the invoice:
--          invoice total - credit memos already added against it (not cancelled), each one's invoice
--          picked by the same rule
--   70004  nothing copied, and Customer Ref. No. is not exactly one invoice of this customer - the
--          platform cannot fiscalise it, so it is stopped here instead of failing at the console
--
-- Deliberately NOT refused:
--   * hand-typed lines next to copied ones (nearly all crates). They are allowed; their amount counts
--     toward the total, which is what ZIMRA checks.
--   * updates to a credit memo that is already added, so remarks can still be edited on old ones.
--   * a credit memo whose Customer Ref. No. starts with DCN-. ShopInventory files those credits with ZIMRA
--     first and posts the memo afterwards (DesktopCreditSapPoster), so refusing one here would leave a
--     credit at ZIMRA that SAP never gets. It still counts against its invoice for the next memo.
--
-- Amounts are compared in the invoice's currency: DocTotal when that is the local currency,
-- DocTotalFC otherwise. Compared to the cent.
-- =====================================================================================================
CREATE OR REPLACE PROCEDURE KEF_CREDIT_MEMO_CHECK (
    IN  object_type      NVARCHAR(30),
    IN  transaction_type NCHAR(1),
    IN  doc_key          NVARCHAR(255),
    OUT error            INT,
    OUT error_message    NVARCHAR(200)
)
LANGUAGE SQLSCRIPT
SQL SECURITY INVOKER
READS SQL DATA
AS
BEGIN
    DECLARE kef_entry      INT := 0;
    DECLARE kef_found      INT := 0;
    DECLARE kef_card       NVARCHAR(50) := '';
    DECLARE kef_ref        NVARCHAR(100) := '';
    DECLARE kef_ref_num    NVARCHAR(100) := '';
    DECLARE kef_ref_ok     INT := 0;
    DECLARE kef_ref_count  INT := 0;
    DECLARE kef_ref_inv    INT := 0;
    DECLARE kef_cur        NVARCHAR(3) := '';
    DECLARE kef_total      DECIMAL(21, 6) := 0;
    DECLARE kef_invoices   INT := 0;
    DECLARE kef_invoice    INT := 0;
    DECLARE kef_main_cur   NVARCHAR(3) := '';
    DECLARE kef_inv_found  INT := 0;
    DECLARE kef_inv_num    INT := 0;
    DECLARE kef_inv_card   NVARCHAR(50) := '';
    DECLARE kef_inv_cur    NVARCHAR(3) := '';
    DECLARE kef_inv_total  DECIMAL(21, 6) := 0;
    DECLARE kef_credited   DECIMAL(21, 6) := 0;
    DECLARE kef_left       DECIMAL(21, 6) := 0;
    DECLARE kef_latest     INT := 0;   -- DocNum of the newest memo already crediting the invoice
    DECLARE kef_same       INT := 0;   -- ... and of the newest one for exactly this memo's amount
    -- Credits added before this one count against the invoice. At add time that is every other credit
    -- memo; for a draft, every credit memo. Bounding by DocEntry is what lets the replay script ask
    -- the same question of a credit memo added weeks ago.
    DECLARE kef_before     INT := 2147483647;

    error := 0;
    error_message := N'';

    IF (:object_type = '14' AND :transaction_type = 'A')
       OR (:object_type = '112' AND (:transaction_type = 'A' OR :transaction_type = 'U')) THEN

        kef_entry := TO_INTEGER(:doc_key);
        SELECT IFNULL(MAX("MainCurncy"), '') INTO kef_main_cur FROM OADM;

        IF :object_type = '14' THEN
            -- CANCELED 'C' is the cancellation document SAP adds when a memo is cancelled: not a credit.
            SELECT COUNT(*), IFNULL(MAX("CardCode"), ''), IFNULL(MAX(TRIM("NumAtCard")), ''), IFNULL(MAX("DocCur"), ''),
                   IFNULL(MAX(CASE WHEN "DocCur" = :kef_main_cur THEN "DocTotal" ELSE "DocTotalFC" END), 0)
              INTO kef_found, kef_card, kef_ref, kef_cur, kef_total
              FROM ORIN
             WHERE "DocEntry" = :kef_entry AND "CANCELED" = 'N';

            SELECT COUNT(DISTINCT "BaseEntry"), IFNULL(MIN("BaseEntry"), 0)
              INTO kef_invoices, kef_invoice
              FROM RIN1
             WHERE "DocEntry" = :kef_entry AND "BaseType" = 13 AND "BaseEntry" IS NOT NULL;

            kef_before := :kef_entry;
        ELSE
            -- Only open credit memo drafts. A draft closes when it is added, and the credit memo it
            -- became is checked on its own add.
            SELECT COUNT(*), IFNULL(MAX("CardCode"), ''), IFNULL(MAX(TRIM("NumAtCard")), ''), IFNULL(MAX("DocCur"), ''),
                   IFNULL(MAX(CASE WHEN "DocCur" = :kef_main_cur THEN "DocTotal" ELSE "DocTotalFC" END), 0)
              INTO kef_found, kef_card, kef_ref, kef_cur, kef_total
              FROM ODRF
             WHERE "DocEntry" = :kef_entry AND "ObjType" = '14' AND "DocStatus" = 'O' AND "CANCELED" = 'N';

            SELECT COUNT(DISTINCT "BaseEntry"), IFNULL(MIN("BaseEntry"), 0)
              INTO kef_invoices, kef_invoice
              FROM DRF1
             WHERE "DocEntry" = :kef_entry AND "BaseType" = 13 AND "BaseEntry" IS NOT NULL;
        END IF;

        -- Already filed with ZIMRA by ShopInventory: SAP has to take it (see the header).
        IF :kef_ref LIKE 'DCN-%' THEN
            kef_found := 0;
        END IF;

        -- Customer Ref. No. first: the DocNum of exactly one of this customer's invoices names the invoice,
        -- whatever the lines are copied from. Digits only, as the platform reads it; leading zeros dropped
        -- and at most 9 digits left, so TO_INTEGER cannot overflow. Cancelled means CANCELED 'Y' alone, as
        -- to the platform: 'C' is the invoice SAP adds when a credit memo is cancelled, and it is live there.
        IF :kef_found > 0 THEN
            kef_ref_num := LTRIM(:kef_ref, '0');
            SELECT CASE WHEN :kef_ref LIKE_REGEXPR '^[0-9]+$' AND LENGTH(:kef_ref_num) BETWEEN 1 AND 9 THEN 1 ELSE 0 END
              INTO kef_ref_ok FROM DUMMY;
            IF :kef_ref_ok = 1 THEN
                SELECT COUNT(*), IFNULL(MAX("DocEntry"), 0)
                  INTO kef_ref_count, kef_ref_inv
                  FROM OINV
                 WHERE "DocNum" = TO_INTEGER(:kef_ref_num) AND "CardCode" = :kef_card AND "CANCELED" <> 'Y';
            END IF;
        END IF;

        IF :kef_found > 0 AND :kef_ref_count = 1 THEN
            kef_invoice := :kef_ref_inv;
            kef_invoices := 1;

        ELSEIF :kef_found > 0 AND :kef_invoices > 1 THEN
            error := 70001;
            error_message := LEFT(N'KEF: this credit note copies from ' || TO_NVARCHAR(:kef_invoices)
                || N' invoices. ZIMRA takes one invoice per credit note: raise a separate credit note for each invoice.', 200);

        ELSEIF :kef_found > 0 AND :kef_invoices = 0 THEN
            -- Nothing copied, and Customer Ref. No. names none of this customer's invoices.
            error := 70004;
            error_message := LEFT(CASE WHEN :kef_ref_count > 1
                THEN N'KEF: ' || :kef_card || N' has ' || TO_NVARCHAR(:kef_ref_count) || N' invoices numbered '
                     || :kef_ref || N'. Create the credit note with Copy From on the invoice instead.'
                ELSE N'KEF: nothing is copied from an invoice, and Customer Ref. No. ''' || LEFT(:kef_ref, 20)
                     || N''' is not an invoice of ' || :kef_card
                     || N'. Use Copy From, or put the invoice number in Customer Ref. No.'
                END, 200);
        END IF;

        IF :error = 0 AND :kef_found > 0 AND :kef_invoices = 1 THEN
            SELECT COUNT(*), IFNULL(MAX("DocNum"), 0), IFNULL(MAX("CardCode"), ''), IFNULL(MAX("DocCur"), ''),
                   IFNULL(MAX(CASE WHEN "DocCur" = :kef_main_cur THEN "DocTotal" ELSE "DocTotalFC" END), 0)
              INTO kef_inv_found, kef_inv_num, kef_inv_card, kef_inv_cur, kef_inv_total
              FROM OINV
             WHERE "DocEntry" = :kef_invoice;

            IF :kef_inv_found > 0 AND :kef_cur <> :kef_inv_cur THEN
                error := 70002;
                error_message := LEFT(N'KEF: this credit note is in ' || :kef_cur || N' but invoice '
                    || TO_NVARCHAR(:kef_inv_num) || N' is in ' || :kef_inv_cur
                    || N'. A credit note must be in its invoice''s currency.', 200);

            ELSEIF :kef_inv_found > 0 THEN
                -- Every earlier credit memo the platform files against this invoice, at its full total, its
                -- invoice picked by the same rule: the one of its customer's invoices its Customer Ref. No.
                -- names ("Names" counts them: none or several names nothing), else the one invoice its lines
                -- were copied from. Only a memo copied from this invoice or naming it can be one, so the read
                -- starts from those. The number is compared as text, so a Customer Ref. No. that is not a
                -- number is never converted. Joins only, no correlated subqueries.
                SELECT IFNULL(SUM(c."Amount"), 0),
                       IFNULL(MAX(c."DocNum"), 0),
                       IFNULL(MAX(CASE WHEN ROUND(c."Amount", 2) = ROUND(:kef_total, 2) THEN c."DocNum" END), 0)
                  INTO kef_credited, kef_latest, kef_same
                  FROM (SELECT o."DocNum",
                               CASE WHEN o."DocCur" = :kef_main_cur THEN o."DocTotal" ELSE o."DocTotalFC" END AS "Amount",
                               COUNT(DISTINCT i."DocEntry")  AS "Names",
                               MAX(i."DocEntry")             AS "Named",
                               COUNT(DISTINCT l."BaseEntry") AS "Copied",
                               MIN(l."BaseEntry")            AS "CopiedFrom"
                          FROM (SELECT "DocEntry" FROM RIN1
                                 WHERE "BaseType" = 13 AND "BaseEntry" = :kef_invoice
                                UNION
                                SELECT "DocEntry" FROM ORIN
                                 WHERE "CardCode" = :kef_inv_card
                                   AND LTRIM(TRIM("NumAtCard"), '0') = TO_NVARCHAR(:kef_inv_num)) k
                         INNER JOIN ORIN o ON o."DocEntry" = k."DocEntry"
                          LEFT JOIN RIN1 l ON l."DocEntry" = o."DocEntry" AND l."BaseType" = 13
                          LEFT JOIN OINV i ON i."CardCode" = o."CardCode" AND i."CANCELED" <> 'Y'
                                          AND TO_NVARCHAR(i."DocNum") = LTRIM(TRIM(o."NumAtCard"), '0')
                         WHERE o."CANCELED" = 'N'
                           AND o."DocCur" = :kef_inv_cur
                           AND o."DocEntry" < :kef_before
                         GROUP BY o."DocEntry", o."DocNum", o."DocCur", o."DocTotal", o."DocTotalFC") c
                 WHERE (c."Names" = 1 AND c."Named" = :kef_invoice)
                    OR (c."Names" <> 1 AND c."Copied" = 1 AND c."CopiedFrom" = :kef_invoice);

                kef_left := :kef_inv_total - :kef_credited;

                IF ROUND(:kef_total, 2) > ROUND(:kef_left, 2) THEN
                    error := 70003;
                    error_message := LEFT(N'KEF: ' || TO_NVARCHAR(TO_DECIMAL(:kef_total, 19, 2))
                        || N' is more than is left on invoice ' || TO_NVARCHAR(:kef_inv_num) || N': '
                        || TO_NVARCHAR(TO_DECIMAL(:kef_inv_total, 19, 2)) || N' invoiced, '
                        || TO_NVARCHAR(TO_DECIMAL(:kef_credited, 19, 2)) || N' already credited, '
                        || TO_NVARCHAR(TO_DECIMAL(GREATEST(:kef_left, 0), 19, 2)) || N' left.'
                        -- The same amount again is nearly always the same return keyed twice, or a replacement
                        -- for a memo nobody cancelled, so that memo is the one to name.
                        || CASE WHEN :kef_same > 0
                                THEN N' Credit note ' || TO_NVARCHAR(:kef_same)
                                     || N' is for the same amount: if this replaces it, cancel it first.'
                                WHEN :kef_latest > 0
                                THEN N' Reduce it, or cancel the one it replaces first (latest: '
                                     || TO_NVARCHAR(:kef_latest) || N').'
                                ELSE N' Reduce the credit note.' END, 200);
                END IF;
            END IF;
        END IF;
    END IF;
END;
