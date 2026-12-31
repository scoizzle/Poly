namespace Poly.Tests.TestHelpers;

/// <summary>One fixture the <see cref="PackOracle"/> compiles and boots. <paramref name="Poly"/> is the
/// "Minimal reproduction" block of the named issue, verbatim. <paramref name="ListPath"/> is a GET
/// route that returns a JSON array once the host is up. A fixture with
/// <paramref name="Boots"/> false never reaches the oracle; <paramref name="NotBootingReason"/> names why.</summary>
public sealed record PackOracleDomain(
    string Name,
    string Poly,
    string ListPath,
    bool Boots = true,
    string? NotBootingReason = null) {
    public override string ToString() => Name;
}

/// <summary>The oracle's fixture catalog. <see cref="Subset"/> is the PR-tier boot set (OQ-10, #677):
/// exactly two domains. <see cref="Full"/> is every fixture that boots.</summary>
public static class PackOracleDomains {
    /// <summary>#588 Minimal reproduction. Product and Order roots, stages, enum default.</summary>
    public static PackOracleDomain Inventory588 { get; } = new(
        "Inventory588",
        """
        domain Inventory
        uses sqlite
        uses http

        Category: public enum { Tools, Toys, Food }

        Product: public entity {
          Sku: Text unique length(3, 12) pattern("^[A-Z0-9]+$")
          Name: Text length(1, 50)
          Price: Number range(0, 10000)
          Stock: Number range(0, 100000) default(0)
          Cat: Category default(Tools)
          Note: Text optional length(0, 100)
        }

        Order: public entity {
          Qty: Number range(1, 100)
          Total: Number range(0, 1000000)
          Draft: stage { Submit: public action { transition to Placed } }
          Placed: stage {}
        }
        """,
        "/api/orders");

    /// <summary>#559 Minimal reproduction. It has no <c>uses http</c>, so poly emits no Program.cs and
    /// there is nothing to boot. It stays in the catalog so the issue is named, not forgotten.</summary>
    public static PackOracleDomain Logistics559 { get; } = new(
        "Logistics559",
        """
        domain Logistics
        uses sqlite
        Shipment: public entity {
          Reference: Text unique length(4, 20)
          WeightKg: Number range(1, 40000)
          Declared: Decimal range(0, 1000000)
        }
        """,
        "/api/shipments",
        Boots: false,
        NotBootingReason: "#559: the reproduction has no 'uses http', so no Program.cs is emitted and there is no host to boot");

    /// <summary>#560 Minimal reproduction, with the shipped shape's <c>via</c> back-reference so the child is an aggregate
    /// member: a stored <c>Shipment</c> watches its holds' <c>Closed</c> stage. The parent handler must run after a reload.</summary>
    public static PackOracleDomain Shipment560 { get; } = new(
        "Shipment560",
        """
        domain Logistics
        uses sqlite
        uses http

        Shipment: public entity {
          Reference: Text unique
          Note: Text optional
          holds: many CustomsHold
          Hold: public action (reason: Text) {
            create in holds { Reason: reason }
          }
          when holds Closed {
            assign Note to "hold cleared"
          }
        }

        CustomsHold: public entity {
          Reason: Text
          Cleared: Boolean default(false)
          holder: Shipment via holds
          Open: stage {
            Clear: public action {
              assign Cleared to true
              transition to Closed
            }
          }
          Closed: stage { }
        }
        """,
        "/api/shipments");

    /// <summary>#560 without a back-navigation: the watched child is a root, so its route is top-level and nothing on it
    /// names the watcher. The child has no natural key either.</summary>
    public static PackOracleDomain RootChild560 { get; } = new(
        "RootChild560",
        """
        domain Ship
        uses http
        uses sqlite
        Shipment: public entity {
          Code: Text unique
          Note: Text optional
          holds: many CustomsHold
          Hold: public action -> CustomsHold { create in holds { Cleared: false } }
          when holds Closed { assign Note to "hold cleared" }
        }
        CustomsHold: public entity {
          Cleared: Boolean
          Open: stage { Clear: public action { assign Cleared to true transition to Closed } }
          Closed: stage { }
        }
        """,
        "/api/shipments");

    /// <summary>#560: an owned child on its nested route. The handler counts, so running it twice is a different answer.</summary>
    public static PackOracleDomain OwnedChild560 { get; } = new(
        "OwnedChild560",
        """
        domain Watch
        uses http
        uses sqlite
        Owner: public entity {
          Code: Text unique
          Closed: Number default(0)
          tickets: many owned Ticket
          Open: public action (code: Text) -> Ticket { create in tickets { Code: code } }
          when tickets Done { assign Closed to Closed + 1 }
        }
        Ticket: public entity {
          Code: Text unique
          owner: Owner
          Live: stage { Close: public action { transition to Done } }
          Done: stage { }
        }
        """,
        "/api/owners");

    /// <summary>#560: a non-owned back-navigation (top-level child route), a handler that reads its own navigations, two watcher
    /// types of one publisher (a collection and a to-one, the second stage-scoped), routes that transition other entities, and a
    /// cascade whose second and third watchers (<c>Fleet</c>, <c>Company</c>) are reachable only from the watcher before them.</summary>
    public static PackOracleDomain Fleet560 { get; } = new(
        "Fleet560",
        """
        domain Fleets
        uses http
        uses sqlite

        Company: public entity {
          Code: Text unique
          Busy: Number default(0)
          fleets: many Fleet
          AddFleet: public action (code: Text) -> Fleet { create in fleets { Code: code } }
          when fleets Working { assign Busy to Busy + 1 }
        }

        Fleet: public entity {
          Code: Text unique
          Released: Number default(0)
          shipments: many Shipment
          AddShipment: public action (code: Text) -> Shipment { create in shipments { Code: code } }
          ClearAll: public action { for shipments as s invoke s.ClearHolds }
          Idle: stage { when shipments Cleared { assign Released to Released + 1 transition to Working } }
          Working: stage { when shipments Cleared { assign Released to Released + 10 } }
        }

        Carrier: public entity { Code: Text unique  Name: Text }

        Shipment: public entity {
          Code: Text unique
          Fired: Number default(0)
          Held: Number default(0)
          Weight: Number default(0)
          By: Text optional
          carrier: owned Carrier optional
          holds: many CustomsHold
          SetCarrier: public action (code: Text) -> Carrier { create in carrier { Code: code  Name: "acme" } }
          Hold: public action (code: Text, qty: Number) -> CustomsHold { create in holds { Code: code  Qty: qty } }
          ClearHolds: public action { for holds as h where h in Open invoke h.Clear }
          when holds Closed {
            assign Fired to Fired + 1
            assign Held to count holds
            assign Weight to sum holds Qty
            assign By to carrier Name
          }
          Moving: stage { when all holds Closed { transition to Cleared } }
          Cleared: stage { }
        }

        CustomsHold: public entity {
          Code: Text unique
          Qty: Number
          shipment: Shipment optional
          Open: stage { Clear: public action { transition to Closed } }
          Closed: stage { }
        }

        Audit: public entity {
          Code: Text unique
          Seen: Number default(0)
          hold: CustomsHold
          Force: public action { invoke hold.Clear }
          Armed: stage {
            when hold Closed as h { assign Seen to Seen + h Qty }
            Disarm: public action { transition to Off }
          }
          Off: stage { }
        }
        """,
        "/api/companies");

    /// <summary>#560: a create whose initial-stage entry transitions a stored entity (the root <c>POST</c>, and a
    /// <c>create in</c> whose child reaches the entity through an action's entity-typed parameter).</summary>
    public static PackOracleDomain CreateWatch560 { get; } = new(
        "CreateWatch560",
        """
        domain Campus
        uses http
        uses sqlite

        Dept: public entity {
          Code: Text unique
          Full: Number default(0)
          Size: Number default(0)
          courses: many Course
          AddCourse: public action (code: Text) -> Course { create in courses { Code: code } }
          when courses Filled { assign Full to Full + 1  assign Size to count courses }
        }

        Course: public entity {
          Code: Text unique
          Open: stage { Fill: public action { transition to Filled } }
          Filled: stage { }
        }

        Section: public entity {
          Code: Text unique
          course: Course
          Started: stage { entry { invoke course.Fill } }
        }

        Planner: public entity {
          Code: Text unique
          seats: many Seat
          Plan: public action (code: Text, target: Course) -> Seat { create in seats { Code: code  course: target } }
        }

        Seat: public entity {
          Code: Text unique
          course: Course
          Held: stage { entry { invoke course.Fill } }
        }
        """,
        "/api/depts");

    /// <summary>#560: an entity that watches its own kind, so one finished leaf climbs to the root, and a handler that creates.</summary>
    public static PackOracleDomain Tree560 { get; } = new(
        "Tree560",
        """
        domain Tree
        uses http
        uses sqlite
        Job: public entity {
          Code: Text unique
          Fired: Number default(0)
          jobs: many Job
          marks: many owned Mark
          AddJob: public action (code: Text) -> Job { create in jobs { Code: code } }
          CountMarks: public action { assign Fired to count marks }
          Open: stage {
            Finish: public action { transition to Done }
            when all jobs Done { create in marks { Label: "all" } transition to Done }
          }
          Done: stage { }
        }
        Mark: public entity { Label: Text }
        """,
        "/api/jobs");

    /// <summary>#560: a many-to-many <c>when</c>. The course finds its student through a join table.</summary>
    public static PackOracleDomain ManyWatch560 { get; } = new(
        "ManyWatch560",
        """
        domain School
        uses http
        uses sqlite
        Course: public entity {
          Code: Text unique
          Gone: Number default(0)
          Size: Number default(0)
          students: many Student
          AddStudent: public action (code: Text) -> Student { create in students { Code: code } }
          when students Left { assign Gone to Gone + 1  assign Size to count students }
        }
        Student: public entity {
          Code: Text unique
          courses: many Course via students
          Here: stage { Leave: public action { transition to Left } }
          Left: stage { }
        }
        """,
        "/api/courses");

    /// <summary>#559, bootable: the issue's Minimal reproduction plus <c>uses http</c>, so the POST route exists. The
    /// SQLite host stores <c>Declared</c> as TEXT, so the range CHECK is what decides whether a valid value saves.
    /// <c>Vault.Amount</c> has whole-number bounds above 2^53, which no double holds exactly: the CHECK must round the
    /// bound and the stored value the same way or it refuses the value at the bound. It
    /// stays out of <see cref="All"/>; <see cref="Logistics559"/> keeps the issue's block verbatim.</summary>
    public static PackOracleDomain Shipment559 { get; } = new(
        "Shipment559",
        """
        domain Logistics
        uses http
        uses sqlite
        Shipment: public entity {
          Reference: Text unique length(4, 20)
          WeightKg: Number range(1, 40000)
          Declared: Decimal range(0, 1000000)
        }
        Vault: public entity {
          Code: Text unique length(4, 20)
          Amount: Decimal range(9007199254740993, 9007199254741000)
        }
        """,
        "/api/shipments");

    /// <summary>#620 Minimal reproduction. A failing action whose earlier effect is persisted.</summary>
    public static PackOracleDomain Warehouse620 { get; } = new(
        "Warehouse620",
        """
        domain Logistics
        uses http
        uses sqlite

        Warehouse: public entity table("WAREHOUSES") {
          Code: Text unique length(3, 8) column("WH_CODE", "VARCHAR(8)")
          Capacity: Number range(0, 100000)
          Used: Number range(0, 100000) default(0)
          Bad: public action (units: Number) { assign Capacity to Capacity + 1 assign Used to units }
        }
        """,
        "/api/warehouses");

    /// <summary>#626 Minimal reproduction. A stage-guarded one-shot action under concurrency.</summary>
    public static PackOracleDomain Inventory626 { get; } = new(
        "Inventory626",
        """
        domain Inventory
        uses sqlite
        uses http
        Order: public entity {
          Qty: Number range(1, 100)
          Total: Number range(0, 1000000)
          Draft: stage { Submit: public action { transition to Placed } }
          Placed: stage { Ship: public action { transition to Shipped } }
          Shipped: stage {}
        }
        """,
        "/api/orders");

    /// <summary>#658 Minimal reproduction. A policy over a to-one navigation.</summary>
    public static PackOracleDomain Desk658 { get; } = new(
        "Desk658",
        """
        domain Desk
        uses http
        uses sqlite

        User: public entity {
          Email: Text unique
        }

        Project: public entity {
          Key: Text unique
          tasks: many Task
          FileTask: public action (who: User) {
            create in tasks { assignee: who }
          }
        }

        Task: public entity {
          assignee: User
          Assigned: policy { assignee exists }
          Todo: stage {
            Triage: public action require Assigned { transition to Done }
          }
          Done: stage { }
        }
        """,
        "/api/users");

    /// <summary>#653 Minimal reproduction. A read-modify-write counter.</summary>
    public static PackOracleDomain Tally653 { get; } = new(
        "Tally653",
        """
        domain Counter
        uses http
        uses sqlite

        Tally: public entity {
          Name: Text unique length(1, 20)
          N: Number default(0) range(0, 1000000)
          Bump: public action { assign N to N + 1 }
        }
        """,
        "/api/tallies");

    /// <summary>#675 (Q13 ruling) designated initial stage. <c>Draft</c> is declared first, so <c>Open</c>
    /// is only initial because the header says so. The unique <c>Code</c> gives the POST a Location and the
    /// created row its own read route, clear of #589's unserialised synthetic id.</summary>
    public static PackOracleDomain Fulfillment675 { get; } = new(
        "Fulfillment675",
        """
        domain Fulfillment
        uses sqlite
        uses http

        Order: public entity initial(Open) {
          Code: Text unique length(3, 8)
          Draft: stage {}
          Open: stage {}
        }
        """,
        "/api/orders");

    /// <summary>L-22b (#604), A11 owner ruling. A public entity navigates to an internal entity: the navigation
    /// prints internal and the pack maps it explicitly, so the app boots and the nested route reads the lines.</summary>
    public static PackOracleDomain PublicOrderInternalLine604 { get; } = new(
        "PublicOrderInternalLine604",
        """
        domain Shop
        uses sqlite
        uses http

        OrderLine: public entity {
          Qty: Number range(1, 100)
        }

        Order: public entity {
          Code: Text unique length(3, 8)
          Total: Number default(0)
          lines: many OrderLine
          AddLine: public action (qty: Number) { create in lines { Qty: qty } }
        }
        """,
        "/api/orders");

    /// <summary>L-22b: an owned many navigation to an internal entity whose own side declares the inverse (<c>via</c> on the
    /// target). The line is an aggregate child, so the nested route reads it back.</summary>
    public static PackOracleDomain PublicOrderOwnedInternalLine604 { get; } = new(
        "PublicOrderOwnedInternalLine604",
        """
        domain Shop
        uses sqlite
        uses http

        OrderLine: public entity {
          Qty: Number range(1, 100)
          order: Order via lines
        }

        Order: public entity {
          Code: Text unique length(3, 8)
          lines: many owned OrderLine
          AddLine: public action (qty: Number) { create in lines { Qty: qty } }
        }
        """,
        "/api/orders");

    /// <summary>L-22b: a one-to-one navigation from a public entity to an internal one.</summary>
    public static PackOracleDomain PublicOrderInternalReceipt604 { get; } = new(
        "PublicOrderInternalReceipt604",
        """
        domain Shop
        uses sqlite
        uses http

        Receipt: public entity {
          Note: Text
        }

        Order: public entity {
          Code: Text unique length(3, 8)
          receipt: one Receipt optional
          Issue: public action (note: Text) { create in receipt { Note: note } }
        }
        """,
        "/api/orders");

    /// <summary>L-22b, reverse shape: the public entity is the child; its singular navigation to the internal parent
    /// is the one that prints internal, and it pairs with the parent's public collection.</summary>
    public static PackOracleDomain PublicLineInternalOrder604 { get; } = new(
        "PublicLineInternalOrder604",
        """
        domain Shop
        uses sqlite
        uses http

        Order: public entity {
          Code: Text unique length(3, 8)
          lines: many owned Line
          AddLine: public action (qty: Number) { create in lines { Qty: qty } }
        }

        Line: public entity {
          Qty: Number range(1, 100)
          order: Order via lines
        }
        """,
        "/api/orders");

    /// <summary>L-22b F4: a BIDIRECTIONAL owned one-to-one from a public entity to an internal one. It was an analysis
    /// error before L-22b and boots since L-15b declared the dependent side of a one-to-one pair (#791).</summary>
    public static PackOracleDomain PublicOrderInternalReceiptBidirectional604 { get; } = new(
        "PublicOrderInternalReceiptBidirectional604",
        """
        domain Shop
        uses sqlite
        uses http

        Receipt: public entity {
          Note: Text
          order: Order via receipt
        }

        Order: public entity {
          Code: Text unique length(3, 8)
          receipt: one owned Receipt optional
          Issue: public action (note: Text) { create in receipt { Note: note } }
        }
        """,
        "/api/orders");

    /// <summary>L-22b closing round: the same two-way one-to-one without `owned` boots too (#791, L-15b).</summary>
    public static PackOracleDomain PublicOrderInternalReceiptTwoWay604 { get; } = new(
        "PublicOrderInternalReceiptTwoWay604",
        """
        domain Shop
        uses sqlite
        uses http

        Receipt: public entity {
          Note: Text
          order: Order via receipt
        }

        Order: public entity {
          Code: Text unique length(3, 8)
          receipt: one Receipt optional
          Issue: public action (note: Text) { create in receipt { Note: note } }
        }
        """,
        "/api/orders");

    /// <summary>L-22 (#604): the same domain with the target marked public. It boots and serves the list route.</summary>
    public static PackOracleDomain PublicOrderPublicLine604 { get; } = new(
        "PublicOrderPublicLine604",
        """
        domain Shop
        uses sqlite
        uses http

        OrderLine: public entity {
          Qty: Number range(1, 100)
        }

        Order: public entity {
          Code: Text unique length(3, 8)
          Total: Number default(0)
          lines: many OrderLine
          Reset: public action { assign Total to 0 }
        }
        """,
        "/api/orders");

    /// <summary>#594: a <c>GET</c> returns the entity with its declared navigations loaded, as the simulator's
    /// <c>get</c> shows them. Both sides of each navigation are <c>public</c>, so the navigation prints and appears in
    /// the entity's JSON; the child's link back to its owner is the cycle <c>ReferenceHandler.IgnoreCycles</c> breaks.
    /// Both children are reachable: <c>lines</c> through an action's <c>create in</c>, <c>tag</c> likewise. It stays out
    /// of <see cref="All"/>: it pins one read behaviour, it is not a catalogue member.</summary>
    public static PackOracleDomain Navigations594 { get; } = new(
        "Navigations594",
        """
        domain Shop
        uses sqlite
        uses http

        Tag: public entity {
          Label: Text length(1, 8)
        }

        OrderLine: public entity {
          Qty: Number range(1, 100)
          order: Order via lines
        }

        Order: public entity {
          Code: Text unique length(3, 8)
          lines: many owned OrderLine
          tag: one Tag optional
          AddLine: public action (qty: Number) { create in lines { Qty: qty } }
          TagIt: public action (label: Text) { create in tag { Label: label } }
        }
        """,
        "/api/orders");

    /// <summary>P-14a (row P-14). One host with every failure the HTTP contract maps: a Range, a unique,
    /// an occupied to-one link, a Stage and a Policy failure.</summary>
    public static PackOracleDomain Failures687 { get; } = new(
        "Failures687",
        """
        domain Failures
        uses http
        uses sqlite

        Child: public entity {
          Code: Text unique length(1, 8)
          Qty: Number range(1, 100)
        }

        Node: public entity {
          Code: Text length(1, 8)
          next: Node optional
          Extend: public action { create in next { Code: "A" } create in next { Code: "B" } }
        }

        Ticket: public entity {
          Code: Text unique length(1, 8)
          Ok: Boolean
          IsOk: policy { Ok is true }
          Draft: stage {
            Go: public action require IsOk { transition to Done }
            Cancel: public action { transition to Closed }
          }
          Done: stage { }
          Closed: stage { }
        }
        """,
        "/api/children");

    /// <summary>P-13a (#912). A single-create action into a to-one: the module's own 409 Link only fires when the host
    /// has loaded the stored link, so the second request is the oracle. It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain NodeLink912 { get; } = new(
        "NodeLink912",
        """
        domain Links
        uses http
        uses sqlite

        Node: public entity {
          Code: Text length(1, 8)
          next: Node optional
          Extend: public action { create in next { Code: "A" } }
        }
        """,
        "/api/nodes");

    /// <summary>P-13a (#658). A guard through a to-one on a root entity (the shape of crm's Lead.Convert): the guard reads
    /// <c>account</c>, which is not a route parent. It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain LeadConvert658 { get; } = new(
        "LeadConvert658",
        """
        domain Leads
        uses http
        uses sqlite

        Account: public entity {
          Name: Text unique length(1, 20)
        }

        Lead: public entity {
          Name: Text unique length(1, 20)
          account: Account optional
          HasAccount: policy { account exists }
          New: stage {
            Attach: public action { create in account { Name: "Acme" } }
            Convert: public action require HasAccount { transition to Converted }
          }
          Converted: stage { }
        }
        """,
        "/api/leads");

    /// <summary>#658, the refusal half of the issue's document. The assignee is <c>optional</c> and the task names its
    /// required <c>project</c> back-navigation, so a task filed without an assignee stays an aggregate child with the
    /// issue's own route shape (an entity whose to-one navigations are all optional is a root, and has no nested
    /// route). <c>FileUnassigned</c> files one, so the guard's false branch is reachable over the same child route.
    /// It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain DeskUnassigned658 { get; } = new(
        "DeskUnassigned658",
        """
        domain Desk
        uses http
        uses sqlite

        User: public entity {
          Email: Text unique
        }

        Project: public entity {
          Key: Text unique
          tasks: many Task
          FileTask: public action (who: User) { create in tasks { assignee: who } }
          FileUnassigned: public action { create in tasks { } }
        }

        Task: public entity {
          project: Project
          assignee: User optional
          Assigned: policy { assignee exists }
          Todo: stage {
            Triage: public action require Assigned { transition to Done }
          }
          Done: stage { }
        }
        """,
        "/api/projects");

    /// <summary>P-13b (ii) (#912): reads at depth. <c>Order</c> reaches <c>Customer.Region.Zone</c> through three links, a line's
    /// product through a quantifier body and a fan-out, and <c>Both</c> takes two products. Each link is made over HTTP by the
    /// module's own <c>create in</c> actions. It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain ReadDepth912 { get; } = new(
        "ReadDepth912",
        """
        domain Depth
        uses http
        uses sqlite

        Zone: public entity {
          Code: Text unique length(1, 8)
          Label: Text
        }

        Region: public entity {
          Code: Text unique length(1, 8)
          Name: Text
          zone: owned Zone optional
          MakeZone: public action -> Zone { create in zone { Code: "z1"  Label: "zl" } }
        }

        Product: public entity {
          Code: Text unique length(1, 8)
          Name: Text
        }

        Customer: public entity {
          Code: Text unique length(1, 8)
          Name: Text
          region: owned Region optional
          Flag: Boolean default(false)
          notes: many Note
          NoteNamed: public action { assign Flag to any notes where product Name is "pn" }
          MakeRegion: public action -> Region { create in region { Code: "r1"  Name: "n0" } }
          AddNote: public action (c: Text, p: Product) -> Note { create in notes { Code: c  product: p } }
        }

        Note: public entity {
          Code: Text unique length(1, 8)
          product: Product
        }

        Order: public entity {
          Code: Text unique length(1, 8)
          Note: Text optional
          Flag: Boolean default(false)
          Every: Boolean default(false)
          customer: owned Customer optional
          lines: many Line via order
          MakeCustomer: public action -> Customer { create in customer { Code: "c1"  Name: "cn" } }
          InRegion: policy { customer region Name is "n0" }
          TwoHop: public action require InRegion { assign Note to customer region Name }
          ThreeHop: public action { assign Note to customer region zone Label }
          AddLine: public action (c: Text, p: Product) -> Line { create in lines { Code: c  product: p } }
          AnyNamed: public action { assign Flag to any lines where product Name is "pn" }
          AllNamed: public action { assign Every to all lines where product Name is "pn" }
          NoteNamed: public action { invoke customer.NoteNamed }
          FanOut: public action { for lines as l invoke l.Look }
          FanTags: public action { for lines as l invoke l.AnyTag }
        }

        Line: public entity {
          Code: Text unique length(1, 8)
          Seen: Text optional
          Flag: Boolean default(false)
          order: Order
          product: Product
          tags: many Tag
          Look: public action { assign Seen to product Name }
          ShowCustomer: public action { assign Seen to order customer region Name }
          AddTag: public action (c: Text, p: Product) -> Tag { create in tags { Code: c  product: p } }
          AnyTag: public action { assign Flag to any tags where product Name is "pn" }
        }

        Tag: public entity {
          Code: Text unique length(1, 8)
          product: Product
        }
        """,
        "/api/orders");

    /// <summary>P-13b (ii) (#912): a <c>when</c> handler whose subscriber is registered in the same request. The new item starts in
    /// <c>Open</c>, the watcher's handler runs <c>invoke region.Copy</c>, and that reads the region's zone. It stays out of
    /// <see cref="All"/>.</summary>
    public static PackOracleDomain Watch912 { get; } = new(
        "Watch912",
        """
        domain Watch
        uses http
        uses sqlite

        Zone: public entity {
          Code: Text unique length(1, 8)
          Label: Text
        }

        Region: public entity {
          Code: Text unique length(1, 8)
          Name: Text
          zone: owned Zone optional
          MakeZone: public action -> Zone { create in zone { Code: "z1"  Label: "zl" } }
          Copy: public action { assign Name to zone Label }
        }

        Watcher: public entity {
          Code: Text unique length(1, 8)
          region: owned Region optional
          items: many Item
          MakeRegion: public action -> Region { create in region { Code: "r1"  Name: "n0" } }
          when items Open { invoke region.Copy }
          AddItem: public action -> Item { create in items { Code: "i1" } }
        }

        Item: public entity {
          Code: Text unique length(1, 8)
          watcher: Watcher via items
          Open: stage { Finish: public action { transition to Done } }
          Done: stage { }
        }
        """,
        "/api/watchers");

    /// <summary>P-13b (ii) (#912): one row reached through two paths. <c>Go(p)</c> adds a line that watches <c>p</c> and closes the
    /// order's own product; when <c>p</c> is that product the handler reads <c>p.Zone</c>. It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain SameRow912 { get; } = new(
        "SameRow912",
        """
        domain Alias
        uses http
        uses sqlite

        Zone: public entity {
          Code: Text unique length(1, 8)
          Label: Text
        }

        Product: public entity {
          Code: Text unique length(1, 8)
          Name: Text
          zone: owned Zone optional
          MakeZone: public action (code: Text) -> Zone { create in zone { Code: code  Label: code } }
          Copy: public action { assign Name to zone Label }
          Open: stage { Close: public action { transition to Closed } }
          Closed: stage { }
        }

        Order: public entity {
          Code: Text unique length(1, 8)
          product: owned Product optional
          lines: many Line via order
          MakeProduct: public action -> Product { create in product { Code: "p1"  Name: "n0" } }
          Go: public action (p: Product) { create in lines { Code: "l1"  product: p }  invoke product.Close }
        }

        Line: public entity {
          Code: Text unique length(1, 8)
          order: Order
          product: Product
          when product Closed { invoke product.Copy }
        }
        """,
        "/api/orders");

    /// <summary>P-13b (ii) (#912): two parameters of one entity type. <c>Both</c> adds a line for each product; a new line's
    /// entry effect copies its own product's name, so a host that bound both parameters to one local answers the same name twice.
    /// It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain TwoParams912 { get; } = new(
        "TwoParams912",
        """
        domain Pair
        uses http
        uses sqlite

        Product: public entity {
          Code: Text unique length(1, 8)
          Name: Text
        }

        Order: public entity {
          Code: Text unique length(1, 8)
          lines: many Line via order
          Both: public action (a: Product, b: Product) {
            create in lines { Code: "l1"  product: a }
            create in lines { Code: "l2"  product: b }
          }
        }

        Line: public entity {
          Code: Text unique length(1, 8)
          Seen: Text optional
          order: Order
          product: Product
          Fresh: stage { entry { assign Seen to product Name } }
        }
        """,
        "/api/orders");

    /// <summary>P-13b (ii) (#912): generated locals are unique by construction. <c>Customer</c> then its <c>Region</c> and the
    /// navigation <c>CustomerRegion</c> would both name a local <c>entityCustomerRegion</c> if locals were just path
    /// concatenations; one action reads through both. It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain Names912 { get; } = new(
        "Names912",
        """
        domain Names
        uses http
        uses sqlite

        Zone: public entity {
          Code: Text unique length(1, 8)
          Label: Text
        }

        Region: public entity {
          Code: Text unique length(1, 8)
          zone: owned Zone optional
          MakeZone: public action -> Zone { create in zone { Code: "z1"  Label: "first" } }
        }

        Customer: public entity {
          Code: Text unique length(1, 8)
          region: owned Region optional
          MakeRegion: public action -> Region { create in region { Code: "r1" } }
        }

        Other: public entity {
          Code: Text unique length(1, 8)
          zone: Zone optional
          MakeZone: public action -> Zone { create in zone { Code: "z2"  Label: "second" } }
        }

        Order: public entity {
          Code: Text unique length(1, 8)
          Note: Text optional
          Second: Text optional
          customer: owned Customer optional
          customerRegion: owned Other optional
          MakeCustomer: public action -> Customer { create in customer { Code: "c1" } }
          MakeOther: public action -> Other { create in customerRegion { Code: "x1" } }
          Both: public action {
            assign Note to customer region zone Label
            assign Second to customerRegion zone Label
          }
        }
        """,
        "/api/orders");

    /// <summary>L-08b half 2 (#683, #687): a root with one required value of each type a POST can omit. Its DSL carries no
    /// <c>uses</c> line of its own, so <see cref="RequiredOmittedSimulatorDsl"/> (the same entity without the host
    /// libraries) runs on the simulator unchanged. It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain RequiredOmitted683 { get; } = new(
        "RequiredOmitted683",
        """
        domain Required
        uses http
        uses sqlite
        uses temporal

        Grade: public enum { Low, High }

        Gizmo: public entity {
          Label: Text
          Qty: Number
          Active: Boolean
          Born: Date
          Tier: Grade
          Price: Decimal
          Stamp: DateTime
          Clock: Time
          Span: Duration
        }
        """,
        "/api/gizmos");

    /// <summary>L-15a (#683), P-11b (#687): <c>Order</c> has a required link and no parent, so it is an aggregate root whose
    /// <c>Create</c> answers Required unless the link is supplied. <c>Customer</c> has no natural key (a shadow key), so
    /// there is no value a POST body could carry for the link and <c>Order</c> keeps no POST route. It stays out of
    /// <see cref="All"/>.</summary>
    public static PackOracleDomain RequiredLink683 { get; } = new(
        "RequiredLink683",
        """
        domain Shop
        uses http
        uses sqlite

        Customer: public entity {
          Name: Text
        }

        Order: public entity {
          Number: Text
          customer: Customer
        }
        """,
        "/api/orders");

    /// <summary>P-11b (#687): university-shaped, with natural keys so the whole flow is reachable over HTTP. <c>Section</c>
    /// has a required <c>course</c> (a root: <c>Course</c> has no collection of sections), so its POST body carries the
    /// course's key. Course, section, student and enroll, then <c>Close</c> (a policy that reads through the link). It stays
    /// out of <see cref="All"/>; <see cref="WithoutHostLibraries"/> is its simulator side.</summary>
    public static PackOracleDomain CreateLink11b { get; } = new(
        "CreateLink11b",
        """
        domain Campus
        uses http
        uses sqlite

        Course: public entity {
          Code: Text unique
          Credits: Number
        }

        Student: public entity {
          Email: Text unique
          OpenCredits: Number default(0)
          enrollments: many Enrollment via student
          Enroll: public action (offering: Section) -> Enrollment {
            assign OpenCredits to OpenCredits + 3
            create in enrollments { section: offering }
          }
        }

        Section: public entity {
          Code: Text unique
          Cap: Number
          course: Course
          enrollments: many Enrollment via section
          BigCourse: policy { course Credits >= 3 }
          Open: stage {
            Close: public action require BigCourse { transition to Closed }
          }
          Closed: stage { }
        }

        Enrollment: public entity {
          section: Section
          student: Student
        }
        """,
        "/api/courses");

    /// <summary>P-11b (#687): two required links to targets of the SAME type, with a policy per link that reads through it,
    /// so a swapped pair is a different answer. It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain TwoLinks11b { get; } = new(
        "TwoLinks11b",
        """
        domain Flights
        uses http
        uses sqlite

        Airport: public entity {
          Code: Text unique
          Capacity: Number
        }

        Route: public entity {
          Code: Text unique
          Hits: Number default(0)
          origin: Airport
          destination: Airport
          BigOrigin: policy { origin Capacity >= 100 }
          BigDestination: policy { destination Capacity >= 100 }
          FromBig: public action require BigOrigin { assign Hits to Hits + 1 }
          ToBig: public action require BigDestination { assign Hits to Hits + 1 }
        }
        """,
        "/api/airports");

    /// <summary>P-11b (#687): the section's initial entry reads through the link and one hop further (<c>course region Name</c>),
    /// so the create route must load the course's <c>Region</c> before it calls <c>Create</c>, from the same read tree an
    /// action route loads. The region is made by a course action (an owned part). It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain CreateLinkReads11b { get; } = new(
        "CreateLinkReads11b",
        """
        domain Chain
        uses http
        uses sqlite

        Region: public entity {
          Code: Text unique
          Name: Text
        }

        Course: public entity {
          Code: Text unique
          region: owned Region optional
          MakeRegion: public action -> Region { create in region { Code: "r1"  Name: "North" } }
        }

        Section: public entity {
          Code: Text unique
          Label: Text optional
          course: Course
          Open: stage { entry { assign Label to course region Name } }
        }
        """,
        "/api/courses");

    /// <summary>A fixture's document without its host libraries: the simulator's side of the same model.</summary>
    public static string WithoutHostLibraries(PackOracleDomain fixture) =>
        fixture.Poly.Replace("uses http\n", "", StringComparison.Ordinal).Replace("uses sqlite\n", "", StringComparison.Ordinal);

    /// <summary>The simulator's side of <see cref="RequiredOmitted683"/>: the same entity, no host libraries.</summary>
    public const string RequiredOmittedSimulatorDsl = """
        domain Required
        uses temporal

        Grade: public enum { Low, High }

        Gizmo: public entity {
          Label: Text
          Qty: Number
          Active: Boolean
          Born: Date
          Tier: Grade
          Price: Decimal
          Stamp: DateTime
          Clock: Time
          Span: Duration
        }
        """;

    /// <summary>E-10a (#923): a required DateTime, Time and Duration on a creatable root. Stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain Temporal923 { get; } = new(
        "Temporal923",
        """
        domain Shop
        uses temporal
        uses sqlite
        uses http

        Thing: public entity {
          Name: Text unique
          Dt: DateTime
          Tm: Time
          Du: Duration
        }
        """,
        "/api/things");

    /// <summary>P (#937): a required and an optional DateTime. The create body carries only Required slots, so the
    /// optional column is written by an action; both converters (<c>DateTime</c> and <c>DateTime?</c>) then run through
    /// the SQLite round trip. Stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain UtcRoundtrip937 { get; } = new(
        "UtcRoundtrip937",
        """
        domain Roundtrip
        uses temporal
        uses sqlite
        uses http

        Thing: public entity {
          Name: Text unique
          Dt: DateTime
          Maybe: DateTime optional
          Set: public action (at: DateTime) { assign Maybe to at }
        }
        """,
        "/api/things");

    /// <summary>#654 Minimal reproduction. <c>DateTime + Duration value</c> in an action body runs on the generated
    /// HTTP host. Stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain Slots654 { get; } = new(
        "Slots654",
        """
        domain Slots
        uses temporal
        uses sqlite
        uses http

        Slot: public entity {
          Name: Text unique
          Start: DateTime
          Len: Duration
          Stop: DateTime optional
          Extend: public action { assign Stop to Start + Len }
        }
        """,
        "/api/slots");

    /// <summary>P-11 (#940): an action's entity argument whose target has a Number (<c>long</c>), a Date
    /// (<c>DateOnly</c>) or a Text key — every key kind a <c>string</c> member cannot carry as itself (for the two
    /// value kinds, the member does not even compile against the column, CS0019). <c>Student</c> is the route subject (a
    /// Text natural key) so the actions are reachable, and one assign reads the target through the argument. Stays out
    /// of <see cref="All"/>.</summary>
    public static PackOracleDomain ActionKeyArgument940 { get; } = new(
        "ActionKeyArgument940",
        """
        domain Enroll
        uses temporal
        uses sqlite
        uses http

        Course: public entity {
          Seq: Number unique
          Name: Text
        }

        Day: public entity {
          On: Date unique
          Label: Text
        }

        Student: public entity {
          Email: Text unique
          Joined: Text optional
          Join: public action (course: Course) { assign Joined to course Name }
          Attend: public action (day: Day) { }
        }
        """,
        "/api/students");

    /// <summary>P-11 (#940): an action's entity argument whose target has a shadow (<c>int</c>) key. A <c>string</c>
    /// member reaches <c>FindAsync</c> with the wrong type, and every call answers 500. The route subject is a Text key
    /// so the action is reachable; the shadow id is not (P-12), so only the 404 is pinned. Stays out of
    /// <see cref="All"/>.</summary>
    public static PackOracleDomain ActionShadowKeyArgument940 { get; } = new(
        "ActionShadowKeyArgument940",
        """
        domain Enroll
        uses sqlite
        uses http

        Member: public entity {
          Label: Text
        }

        Student: public entity {
          Email: Text unique
          Pass: public action (member: Member) { }
        }
        """,
        "/api/students");

    /// <summary>E-10a (#924): an enum and an entity named like C# keywords. Stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain KeywordNames924 { get; } = new(
        "KeywordNames924",
        """
        domain Kw
        uses sqlite
        uses http

        event: public enum { A, B }

        Thing: public entity {
          Name: Text unique
          Kind: event
        }

        class: public entity {
          Name: Text unique
        }
        """,
        "/api/things");

    /// <summary>P-12a (#687 row P-12): natural keys of each route-key type (Text, Number, Date), a shadow-key
    /// entity, and a keyed entity with a scalar of several types plus a stage for the body-member contract.
    /// It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain RouteKeys687 { get; } = new(
        "RouteKeys687",
        """
        domain Keys
        uses http
        uses sqlite
        uses temporal

        Grade: public enum { Low, High }

        Customer: public entity {
          Email: Text unique
        }

        Ticket: public entity {
          Seq: Number unique
        }

        Event: public entity {
          Day: Date unique
        }

        Note: public entity {
          Body: Text
        }

        Profile: public entity {
          Handle: Text unique
          Age: Number
          Active: Boolean
          Born: Date
          Tier: Grade
          Price: Decimal
          Draft: stage { Publish: public action { transition to Live } }
          Live: stage {}
        }
        """,
        "/api/customers");

    /// <summary>P-12a fix round: an OPTIONAL unique key is still the route key. <c>Day</c> (Date) is a <c>DateOnly?</c> key, so the
    /// host must compile with it, and a create that omits it succeeds since #611/#634 (an absent optional value is not a key).
    /// Date, not DateTime or Time: a required DateTime/Time/Duration host member does not compile yet (#923).
    /// It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain OptionalKeys687 { get; } = new(
        "OptionalKeys687",
        """
        domain Optional
        uses http
        uses sqlite
        uses temporal

        Slot: public entity {
          Name: Text
          Day: Date unique optional
        }
        """,
        "/api/slots");

    /// <summary>#905. A <c>Binary</c> member is <c>byte[]</c> in the generated host, base64 over JSON
    /// (System.Text.Json's own <c>byte[]</c> encoding). The issue's host did not compile: the create DTO carried
    /// the member as a string (<c>CS1503</c>) and the module's property had no initializer (<c>CS8618</c>).</summary>
    public static PackOracleDomain Binary905 { get; } = new(
        "Binary905",
        """
        domain S
        uses http
        uses sqlite
        Blob: public entity {
          Code: Text unique
          Data: Binary
        }
        """,
        "/api/blobs");

    /// <summary>#563: the EF mapping mirrors the length and default constraints <c>Create</c> enforces, so a row
    /// written outside the domain is held to the same rule. It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain Constraints563 { get; } = new(
        "Constraints563",
        """
        domain Freight
        uses sqlite
        uses http

        Carrier: public entity {
          Name: Text unique length(2, 80)
          Active: Boolean default(true)
        }
        """,
        "/api/carriers");

    /// <summary>#1337: unique keys of every canonical non-Text primitive. A duplicate must answer the
    /// same 409 ProblemDetails the pre-check gives, never a 500 from an EF translation of ToString().
    /// It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain NonTextUnique1337 { get; } = new(
        "NonTextUnique1337",
        """
        domain UniqueNonText
        uses sqlite
        uses http
        uses temporal

        Ticket: public entity {
          Seq: Number unique
          Day: Date unique
          At: DateTime unique
          Price: Decimal unique
          Active: Boolean unique
        }
        """,
        "/api/tickets");

    /// <summary>#1335: SQLite keeps a full-range .NET Decimal and TimeSpan losslessly — the maximum
    /// fractional scale and a duration beyond 24 hours, negative and positive. It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain EdgeValues1335 { get; } = new(
        "EdgeValues1335",
        """
        domain Edges
        uses sqlite
        uses http
        uses temporal

        Reading: public entity {
          Label: Text unique length(1, 20)
          Price: Decimal
          Span: Duration
        }
        """,
        "/api/readings");

    /// <summary>#1330: keyword-named length and range columns emit quoted SQLite CHECKs, so
    /// EnsureCreated creates the schema and the host boots. It stays out of <see cref="All"/>.</summary>
    public static PackOracleDomain KeywordChecks1330 { get; } = new(
        "KeywordChecks1330",
        """
        domain Keywords
        uses sqlite
        uses http

        Item: public entity {
          Group: Text length(3, 3)
          Order: Number range(0, 10)
        }
        """,
        "/api/items");

    public static IReadOnlyList<PackOracleDomain> All { get; } =
        [Inventory588, Logistics559, Warehouse620, Inventory626, Desk658, Tally653, Fulfillment675];

    /// <summary>The PR-tier boot set (OQ-10): exactly Inventory588 and Warehouse620.</summary>
    public static IReadOnlyList<PackOracleDomain> Subset { get; } = [Inventory588, Warehouse620];

    /// <summary>Every fixture that boots.</summary>
    public static IReadOnlyList<PackOracleDomain> Full { get; } = All.Where(d => d.Boots).ToList();
}