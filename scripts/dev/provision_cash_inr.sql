INSERT INTO "LedgerAccounts"
    ("Id", "Code", "Name", "AccountType", "Currency", "Balance", "Version", "IsActive", "CreatedAt")
VALUES
    ('50000000-0000-0000-0000-000000000001',
     'CASH-INR',
     'Bank Cash - INR',
     0,
     'INR',
     0,
     1,
     TRUE,
     CURRENT_TIMESTAMP)
ON CONFLICT ("Code") DO NOTHING;
