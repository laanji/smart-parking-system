-- Physical presence, driver attribution, time review and waived billing are separate facts.
ALTER TABLE dbo.ParkingSessions DROP CONSTRAINT DF_Session_IdentityState;
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT DF_Session_IdentityState DEFAULT 'Unidentified' FOR IdentityState;
UPDATE dbo.ParkingSessions SET IdentityState='Unidentified' WHERE UserId IS NULL AND IdentityState='Confirmed';
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT CK_Session_IdentityMeaning CHECK(
 (UserId IS NULL AND IdentityState='Unidentified') OR
 (UserId IS NOT NULL AND ((BillingWaived=1 AND IdentityState='Unidentified') OR
 (BillingWaived=0 AND IdentityState IN('Confirmed','Disputed','Pending')))));
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT CK_Session_PendingConsent CHECK(IdentityState<>'Pending' OR ManualIdentified=1);
GO
