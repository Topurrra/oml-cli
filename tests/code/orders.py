"""Spec as code: one change that uses every form (tests/speccode-check.ps1 applies it to a blank Reactive module)."""
InvalidOrder = UserException()


class Customer(Entity):
    Name: Text(100, mandatory=True)
    Email: Email(250)


class Order(Entity):
    """A customer's order."""
    CustomerId: Identifier[Customer]
    Total: Decimal(18, 2)
    Status: Text(20) = "New"
    IsPaid: Boolean
    indexes = [{"attributes": ["Status", "IsPaid"]}]


class OrderSummary(Structure):
    Count: Integer
    Sum: Decimal


@server(description="Saves an order after checking it.")
def Order_Save(Order: Order, Note: Text = "") -> Out(Id=Identifier[Order]):
    if Order.CustomerId == NullIdentifier():
        raise InvalidOrder("Pick a customer")
    elif Order.Total < 0 or Length(Note) > 200:
        raise InvalidOrder("Total must be 0 or more")
    Saved = CreateOrUpdateOrder(Source=Order)
    Id = Saved.Id


@server
def Order_Totals(CustomerId: Identifier[Customer]) -> Out(Summary=OrderSummary):
    Orders = node(kind="aggregate", sources=["Order"], filters=["Order.CustomerId = CustomerId"])
    for row in Orders.List:
        Summary.Count += 1
        if row.Order.IsPaid and row.Order.Total % 2 == 0:
            Summary.Sum = Summary.Sum + row.Order.Total


@server
def Order_MarkPaid(OrderId: Identifier[Order]):
    Found = GetOrder(Id=OrderId)
    Rec: Order
    Rec = Found.Record
    Rec.IsPaid = True
    Rec.Status = "Paid" if Rec.Total > 0 else "Free"
    UpdateOrder(Source=Rec)


class OrderCard(Block):
    OrderId: Identifier[Order] = Input()
    Caption: Text = Input(mandatory=False)
    events = [{"name": "OnSelect", "inputs": [{"name": "OrderId", "type": "Order Identifier"}]}]
    view = """
    <Link onClick="Select">Open {Caption}</Link>
    """

    def Select(self):
        trigger(OnSelect, OrderId=OrderId)


class OrderDetail(Screen):
    OrderId: Identifier[Order] = Input()
    view = """
    <Container class="detail">Order detail</Container>
    """


class OrderList(Screen):
    title = "Orders"
    Search: Text
    aggregates = [{"name": "GetOrders", "sources": ["Order"], "filters": ['Index(Order.Status, Search) <> -1 or Search = ""']}]
    view = """
    <Container class="orders" aria-label="Orders">
      Found for {Search}:
      <Input name="SearchInput" bind={Search} prompt="Search" onChange="Reload"/>
      <If condition={GetOrders.List.Empty}>
        No orders yet.
        <Else>
          <List source="GetOrders.List">
            <OrderCard OrderId={GetOrders.List.Current.Order.Id} Caption="order" OnSelect="Open"/>
          </List>
        </Else>
      </If>
      <Button onClick={Pay(OrderId=GetOrders.List.Current.Order.Id)} class="btn btn-primary" enabled={not GetOrders.List.Empty}>Pay first</Button>
    </Container>
    """

    def Reload(self):
        refresh(GetOrders)

    def Open(self, OrderId: Identifier[Order]):
        navigate(OrderDetail, OrderId=OrderId)

    def Pay(self, OrderId: Identifier[Order]):
        try:
            Order_MarkPaid(OrderId=OrderId)
            message("Paid", "success")
            refresh(GetOrders)
        except InvalidOrder as e:
            message("Not paid: " + e.ExceptionMessage, "error")
